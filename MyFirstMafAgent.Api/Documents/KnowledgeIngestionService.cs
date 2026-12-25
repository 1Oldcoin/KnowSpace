using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application.Knowledge;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Infrastructure;
using MyFirstMafAgent.Api.Models;
using MyFirstMafAgent.Api.Options;
using MyFirstMafAgent.Api.Persistence;
using UglyToad.PdfPig;

namespace MyFirstMafAgent.Api.Documents;

/// <summary>
/// 解析进度出口：进度百分比 + 阶段名。
///
/// <para>
/// 刻意做成回调，而不是让任务处理器另起循环去轮询 <c>kb_documents</c>：
/// 轮询方与解析方跑在同一个 <c>SqlSugarScope</c> 执行上下文里，会并发使用<b>同一条</b>
/// Npgsql 连接；解析一旦进入 <see cref="KnowledgeBaseStore.PublishChunksAsync"/> 的写入事务，
/// 轮询查询就会和它互相踩踏（表现为任务侧的随机内部异常，资料则卡在 Processing）。
/// </para>
/// </summary>
/// <param name="progress">进度百分比（0-100）。</param>
/// <param name="stage">当前阶段的中文描述。</param>
/// <param name="cancellationToken">取消令牌。</param>
public delegate Task DocumentProgressReporter(int progress, string stage, CancellationToken cancellationToken);

public sealed class KnowledgeIngestionService(
    LocalDocumentStore documentStore,
    KnowledgeBaseStore knowledgeBase,
    OpenAiCompatibleModelClient modelClient,
    SummaryService summaryService,
    WhisperTranscriptionService whisperTranscriber,
    IWebHostEnvironment environment,
    IOptions<MediaOptions> mediaOptions,
    ILogger<KnowledgeIngestionService> logger)
{
    private const int ChunkSize = 1400;
    private const int ChunkOverlap = 180;
    private const int SummaryPartSize = 6000;

    /// <summary>场景帧少于这个数就认为"场景检测在这段视频上不适用"，改用均匀采样。</summary>
    private const int MinimumSceneFrames = 2;

    private static readonly Regex ShowInfoTimePattern = new(
        @"pts_time:\s*(?<time>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<DocumentUploadResponse> UploadAsync(IFormFile file, CancellationToken cancellationToken)
        => await UploadAsync(file, KnowledgeBaseStore.DefaultKnowledgeBaseId, cancellationToken);

    public async Task<DocumentUploadResponse> UploadAsync(IFormFile file, Guid knowledgeBaseId, CancellationToken cancellationToken)
    {
        if (await knowledgeBase.GetKnowledgeBaseAsync(knowledgeBaseId, cancellationToken) is null)
            throw new ArgumentException("The selected knowledge base does not exist.", nameof(knowledgeBaseId));

        var stored = await documentStore.SaveAsync(file, knowledgeBaseId, cancellationToken);
        var document = new KnowledgeDocument(stored.Id, knowledgeBaseId, stored.FileName, stored.Extension, stored.ContentType,
            stored.SizeBytes, stored.Path, "Queued");
        try
        {
            await knowledgeBase.AddDocumentAsync(document, cancellationToken);
        }
        catch
        {
            if (File.Exists(stored.Path)) File.Delete(stored.Path);
            throw;
        }

        logger.LogInformation("Queued document ingestion for {DocumentId} in knowledge base {KnowledgeBaseId}, {FileName}, {FileSizeBytes} bytes",
            stored.Id, knowledgeBaseId, stored.FileName, stored.SizeBytes);
        return new DocumentUploadResponse(stored.Id.ToString(), stored.FileName, stored.Extension, stored.SizeBytes, "Queued");
    }

    /// <summary>
    /// 用新内容替换已有资料的源文件并重新排队解析。
    ///
    /// <para>
    /// 复用既有链路：Worker 重新解析后由 <c>PublishChunksAsync</c> 生成新的内容版本，
    /// 旧版本标记为 Superseded，索引生命周期据此增量更新。资料 ID 保持不变，
    /// 因此外部的 <c>externalId → documentId</c> 映射不会断。
    /// </para>
    ///
    /// <para>返回 false 表示资料正在排队/处理中，调用方应稍后重试而不是覆盖。</para>
    /// </summary>
    public async Task<bool> ReplaceAsync(
        Guid documentId,
        IFormFile file,
        Guid knowledgeBaseId,
        CancellationToken cancellationToken)
    {
        if (await knowledgeBase.GetDocumentKnowledgeBaseIdAsync(documentId, cancellationToken) is not { } existingKnowledgeBase)
            throw new ArgumentException($"Document '{documentId}' does not exist.", nameof(documentId));

        if (existingKnowledgeBase != knowledgeBaseId)
            throw new ArgumentException(
                $"Document '{documentId}' belongs to knowledge base '{existingKnowledgeBase}', not '{knowledgeBaseId}'.",
                nameof(knowledgeBaseId));

        var previousPath = await knowledgeBase.GetDocumentStoragePathAsync(documentId, cancellationToken);
        var stored = await documentStore.SaveAsync(file, knowledgeBaseId, cancellationToken);

        var replaced = await knowledgeBase.ReplaceDocumentSourceAsync(
            documentId,
            stored.Path,
            stored.FileName,
            stored.ContentType,
            stored.SizeBytes,
            cancellationToken);

        if (!replaced)
        {
            // 资料正在处理中：丢弃刚写入的新文件，让下次同步重试。
            documentStore.DeleteStoredFile(stored.Path);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(previousPath)
            && !string.Equals(previousPath, stored.Path, StringComparison.OrdinalIgnoreCase))
        {
            documentStore.DeleteStoredFile(previousPath);
        }

        logger.LogInformation(
            "Replaced source of document {DocumentId} in knowledge base {KnowledgeBaseId}, {FileName}, {FileSizeBytes} bytes",
            documentId, knowledgeBaseId, stored.FileName, stored.SizeBytes);

        return true;
    }

    /// <summary>
    /// 解析一篇资料：抽取文本（含音视频转写）→ 分块 → 发布内容版本 → 生成摘要。
    ///
    /// <para>
    /// 进度通过 <paramref name="reportProgress"/> 主动上报，调用方<b>不要</b>在解析期间轮询资料表
    /// （原因见 <see cref="DocumentProgressReporter"/>）。回调失败只记日志，不影响解析结果。
    /// </para>
    /// </summary>
    /// <param name="file">已抢占到的排队资料。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="reportProgress">进度回调；非任务调用方可以不传。</param>
    public async Task ProcessAsync(
        QueuedDocument file,
        CancellationToken cancellationToken,
        DocumentProgressReporter? reportProgress = null)
    {
        // 进度写库与回调必须成对出现：库里那份给资料列表/详情用，回调那份给任务中心用。
        async Task SetProgressAsync(int progress, string stage)
        {
            await knowledgeBase.UpdateDocumentProgressAsync(file.Id, progress, stage, cancellationToken);
            if (reportProgress is null) return;

            try
            {
                await reportProgress(progress, stage, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // 进度只是可观测性：上报失败（任务已被回收、连接抖动）不能把解析本身判死。
                logger.LogWarning(exception,
                    "Progress report failed for {DocumentId} at {Progress}%", file.Id, progress);
            }
        }

        try
        {
            string text;
            IReadOnlyList<string>? timelineChunks = null;
            if (LocalDocumentStore.IsVideoExtension(file.Extension))
            {
                var video = await ProcessVideoAsync(file, SetProgressAsync, cancellationToken);
                var transcript = FormatTranscript(video.Transcript);
                var sourceSections = new List<string>();
                if (!string.IsNullOrWhiteSpace(transcript)) sourceSections.Add($"语音转写：\n{transcript}");
                if (video.Frames.Count > 0)
                    sourceSections.Add($"关键画面：\n{string.Join("\n", video.Frames.Select(frame => $"[{MediaTimeline.FormatTime(frame.Start)}] {frame.Text}"))}");
                var summarySource = string.Join("\n\n", sourceSections);
                if (string.IsNullOrWhiteSpace(summarySource))
                    throw new InvalidOperationException("视频中没有可用于总结的语音或关键画面内容。");

                await SetProgressAsync(65, "生成视频摘要");
                // 摘要是"锦上添花"：它需要聊天模型，离线环境配不到。
                // 之前这里任其抛出，结果明明已经转写成功的字幕被一起丢掉，整篇资料变成 Failed。
                var summary = string.Empty;
                try
                {
                    summary = await SummarizeVideoAsync(summarySource, cancellationToken);
                    await knowledgeBase.SetDocumentSummaryAsync(file.Id, summary, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception,
                        "Video summary skipped for {DocumentId}; publishing transcript only", file.Id);
                }

                // 时间轴切片：转写与画面描述按时间合并，每片都以 [hh:mm:ss] 开头，
                // 引用因此能直接定位到"第几分几秒"。摘要本身没有时间坐标，单独放前面。
                var segments = video.Transcript
                    .Select(segment => new MediaSegment(segment.Start, segment.Text))
                    .Concat(video.Frames)
                    .ToList();
                var timeline = MediaTimeline.BuildChunks(segments);
                timelineChunks = string.IsNullOrWhiteSpace(summary)
                    ? timeline
                    : [$"视频摘要：\n{summary}", .. timeline];

                text = string.IsNullOrWhiteSpace(summary)
                    ? $"视频转写：\n{summarySource}"
                    : $"视频摘要：\n{summary}\n\n{summarySource}";
            }
            else if (LocalDocumentStore.IsAudioExtension(file.Extension))
            {
                var audio = await ProcessAudioAsync(file, SetProgressAsync, cancellationToken);
                text = audio.Text;
                timelineChunks = audio.Chunks;
            }
            else
            {
                await SetProgressAsync(10, "提取文档内容");
                text = await ExtractTextAsync(file, SetProgressAsync, cancellationToken);
            }

            // 清洗必须早于切片与哈希：文本里的孤立代理项既算不进稳定哈希，
            // 又会在写库时被 Npgsql 的严格 UTF-8 编码拒绝；Unicode 非字符虽然能入库，
            // 却会让向量模型的 ICU 归一化失败（见 TextSanitizer 注释）。
            text = TextSanitizer.RemoveUnsafeCodePoints(text);
            var parts = (timelineChunks is { Count: > 0 } ? timelineChunks : SplitIntoChunks(text))
                .Select(TextSanitizer.RemoveUnsafeCodePoints)
                .Where(part => part.Length > 0)
                .ToList();
            if (parts.Count == 0)
                throw new InvalidOperationException("No searchable text could be extracted from the file.");

            await SetProgressAsync(70, "写入内容版本");
            var fileHash = await ComputeFileHashAsync(file.StoragePath, cancellationToken);
            var contentHash = ComputeSha256(text);
            var version = await knowledgeBase.PublishChunksAsync(
                file.Id, file.KnowledgeBaseId, fileHash, contentHash, parts, cancellationToken);
            logger.LogInformation("Published document {DocumentId} content version {Version} with {ChunkCount} chunks",
                file.Id, version, parts.Count);

            // 摘要与索引生命周期解耦：摘要失败只记录日志，不影响资料发布和后续索引构建。
            await summaryService.TryGenerateAsync(file.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Document ingestion failed for {DocumentId}, {FileName}", file.Id, file.FileName);

            // 写回失败状态本身也可能失败（例如连接已被并发使用破坏）。
            // 这里既不能掩盖原始异常，也不能让资料停在 Processing——任务处理器会兜底释放，
            // 但如果在这里就把异常重新抛出，处理器拿到的原因会变成写库错误，反而看不到真正的原因。
            try
            {
                await knowledgeBase.SetDocumentStatusAsync(file.Id, "Failed", exception.Message, cancellationToken);
            }
            catch (Exception writeException) when (writeException is not OperationCanceledException)
            {
                logger.LogError(writeException,
                    "Failed to record ingestion failure for {DocumentId}; the job handler will release it", file.Id);
            }
        }
    }

    private async Task<string> ExtractTextAsync(
        QueuedDocument file,
        Func<int, string, Task> setProgress,
        CancellationToken cancellationToken)
    {
        switch (file.Extension)
        {
            case ".txt":
            case ".md":
                // 不能直接 File.ReadAllTextAsync：它默认按 UTF-8 解析并把非法字节替换成 U+FFFD，
                // GBK/GB18030 的中文 TXT 会整篇变成乱码。统一走带编码探测的解码器。
                return PlainTextDecoder.Decode(await File.ReadAllBytesAsync(file.StoragePath, cancellationToken));
            case ".docx":
                using (var document = WordprocessingDocument.Open(file.StoragePath, false))
                    return document.MainDocumentPart?.Document?.Body?.InnerText ?? string.Empty;
            case ".pdf":
                using (var document = PdfDocument.Open(file.StoragePath))
                    return string.Join("\n", document.GetPages().Select(page => page.Text));
            case ".html":
            case ".htm":
                return await HtmlTextExtractor.ExtractTextFromFileAsync(file.StoragePath, cancellationToken);
            case ".png":
            case ".jpg":
            case ".jpeg":
            case ".webp":
            case ".gif":
                return await DescribeImageSafelyAsync(file, setProgress, cancellationToken);
            default:
                throw new InvalidOperationException($"Unsupported file type: {file.Extension}");
        }
    }

    /// <summary>
    /// 图片描述。
    ///
    /// <para>
    /// 视觉描述需要支持图片输入的聊天模型，而离线部署、未配置模型、或模型不支持视觉都会让它失败。
    /// 图片本身已经是“资产”（表情包、截图、扫描件），不能因为描述不出来就整篇 <c>Failed</c>——
    /// 那样用户连原图都看不到。所以失败时退化为一段可检索的兜底文本，并记一条 warning。
    /// </para>
    /// </summary>
    private async Task<string> DescribeImageSafelyAsync(
        QueuedDocument file,
        Func<int, string, Task> setProgress,
        CancellationToken cancellationToken)
    {
        await setProgress(30, "识别图片内容");
        try
        {
            var description = await modelClient.DescribeImageAsync(file.StoragePath, cancellationToken);
            if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
            throw new InvalidOperationException("The vision model returned an empty description.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Image description skipped for {DocumentId}; storing the image without a description", file.Id);
            return $"图片资料：{file.FileName}（未生成图片描述：视觉模型不可用）";
        }
    }

    /// <summary>
    /// 音频（语音、录音、表情包配套音效）→ 归一化采样率 → Whisper 转写 → 可选摘要。
    ///
    /// <para>
    /// 与视频分开的理由：视频还要抽画面、还要描述帧，音频只需要音轨。
    /// 但两者共用同一条归一化命令（单声道 16 kHz），因为 Whisper 就吃这个格式，
    /// 直接喂 mp3/m4a 会随格式与环境变化而失败。
    /// </para>
    ///
    /// <para>没有语音内容（纯音乐/环境音）时不报错，而是发布一条可检索的兜底文本——用户要的是“能存下来”。</para>
    /// </summary>
    private async Task<(string Text, IReadOnlyList<string>? Chunks)> ProcessAudioAsync(
        QueuedDocument file,
        Func<int, string, Task> setProgress,
        CancellationToken cancellationToken)
    {
        var media = mediaOptions.Value;
        var tempDirectory = Path.Combine(Path.GetTempPath(), "MyFirstMafAgent", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        var audioPath = Path.Combine(tempDirectory, "audio.wav");
        try
        {
            await setProgress(15, "提取音频");
            var ffmpegPath = GetFfmpegPath(media.FfmpegPath);
            await RunProcessAsync(ffmpegPath,
                ["-y", "-i", file.StoragePath, "-vn", "-ac", "1", "-ar", "16000", audioPath], cancellationToken);

            await setProgress(40, "Whisper 语音转写");
            var segments = await whisperTranscriber.TranscribeAsync(audioPath, cancellationToken);
            var transcript = FormatTranscript(segments);

            if (string.IsNullOrWhiteSpace(transcript))
                return ($"音频资料：{file.FileName}（未检测到语音内容）", null);

            await setProgress(65, "生成音频摘要");
            var summary = string.Empty;
            try
            {
                summary = await SummarizeAudioAsync(transcript, cancellationToken);
                await knowledgeBase.SetDocumentSummaryAsync(file.Id, summary, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception,
                    "Audio summary skipped for {DocumentId}; publishing transcript only", file.Id);
            }

            // 与视频一致：转写按时间轴切片，引用才能定位到具体秒数。
            var timeline = MediaTimeline.BuildChunks(segments
                .Select(segment => new MediaSegment(segment.Start, segment.Text))
                .ToList());
            var chunks = string.IsNullOrWhiteSpace(summary)
                ? timeline
                : [$"音频摘要：\n{summary}", .. timeline];

            var text = string.IsNullOrWhiteSpace(summary)
                ? $"音频转写：\n{transcript}"
                : $"音频摘要：\n{summary}\n\n音频转写：\n{transcript}";
            return (text, chunks);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private async Task<string> SummarizeAudioAsync(string transcript, CancellationToken cancellationToken)
    {
        var parts = SplitText(transcript, SummaryPartSize, 0);
        var partialSummaries = new List<string>(parts.Count);
        for (var index = 0; index < parts.Count; index++)
        {
            var summary = await modelClient.CompleteChatAsync(
                "你是音频知识库整理助手。根据给定的语音转写，用中文准确提炼内容；不要补充原文没有的信息。",
                $"请总结这段音频内容，保留核心主题、结论和重要名词。片段 {index + 1}/{parts.Count}：\n\n{parts[index]}",
                cancellationToken);
            partialSummaries.Add(summary.Trim());
        }

        if (partialSummaries.Count == 1) return partialSummaries[0];
        return await modelClient.CompleteChatAsync(
            "你是音频知识库整理助手。请把同一段音频的分段摘要合并为一份完整、去重、结构清楚的中文摘要，不要臆测。",
            string.Join("\n\n", partialSummaries.Select((summary, index) => $"分段摘要 {index + 1}：\n{summary}")),
            cancellationToken);
    }

    private async Task<VideoContent> ProcessVideoAsync(
        QueuedDocument file,
        Func<int, string, Task> setProgress,
        CancellationToken cancellationToken)
    {
        var media = mediaOptions.Value;
        var tempDirectory = Path.Combine(Path.GetTempPath(), "MyFirstMafAgent", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        var audioPath = Path.Combine(tempDirectory, "audio.wav");
        try
        {
            await setProgress(10, "提取视频音轨");
            var ffmpegPath = GetFfmpegPath(media.FfmpegPath);
            await RunProcessAsync(ffmpegPath,
                ["-y", "-i", file.StoragePath, "-vn", "-ac", "1", "-ar", "16000", audioPath], cancellationToken);

            await setProgress(35, "Whisper 语音转写");
            var transcript = await whisperTranscriber.TranscribeAsync(audioPath, cancellationToken);
            var frames = media.EnableVideoFrameAnalysis
                ? await DescribeKeyFramesAsync(file, tempDirectory, ffmpegPath, media, setProgress, cancellationToken)
                : [];
            return new VideoContent(transcript, frames);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true);
        }
    }

    /// <summary>
    /// 抽关键画面并让视觉模型描述。
    ///
    /// <para>
    /// 两件事必须同时成立才算“能用画面内容检索”：<b>时间戳要准</b>、<b>画面要有变化的地方</b>。
    /// 所以先按场景切换抽（<c>select='gt(scene,阈值)'</c>），再用 <c>showinfo</c> 把 ffmpeg
    /// 真实输出的 <c>pts_time</c> 读回来——按"第几个文件 × 固定间隔"推算在场景检测下是错的
    /// （帧会被大量丢弃，序号与时间不成比例）。
    /// </para>
    ///
    /// <para>
    /// 抽不到足够场景帧时（幻灯片、固定机位、纯色背景）退化成均匀采样，否则整段视频一片空白。
    /// 视觉模型不可用时只记 warning 并返回已拿到的部分：<b>转写已经成功，不能因为描述失败让整篇资料变 Failed</b>。
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<MediaSegment>> DescribeKeyFramesAsync(
        QueuedDocument file,
        string tempDirectory,
        string ffmpegPath,
        MediaOptions media,
        Func<int, string, Task> setProgress,
        CancellationToken cancellationToken)
    {
        await setProgress(45, "抽取关键画面");

        var framesDirectory = Path.Combine(tempDirectory, "frames");
        Directory.CreateDirectory(framesDirectory);

        var frames = new List<(string Path, TimeSpan Start)>();

        // 1) 场景切换优先。
        var sceneFrames = await TryExtractFramesAsync(
            file, ffmpegPath, framesDirectory, media,
            $"select='gt(scene,{media.FrameSceneThreshold.ToString(CultureInfo.InvariantCulture)})',showinfo,scale=768:-2",
            cancellationToken);
        if (sceneFrames.Count >= MinimumSceneFrames)
        {
            frames = sceneFrames;
        }
        else
        {
            // 2) 退化为均匀采样。先清干净上一次的残留，否则序号会混在一起。
            foreach (var existing in Directory.GetFiles(framesDirectory, "frame-*.jpg"))
            {
                try { File.Delete(existing); } catch (IOException) { }
            }

            frames = await TryExtractFramesAsync(
                file, ffmpegPath, framesDirectory, media,
                $"fps=1/{media.FrameSampleIntervalSeconds},showinfo,scale=768:-2",
                cancellationToken);
            logger.LogInformation(
                "Scene detection produced {SceneFrames} frame(s) for {DocumentId}; fell back to uniform sampling ({Sampled} frame(s))",
                sceneFrames.Count, file.Id, frames.Count);
        }

        if (frames.Count == 0) return [];

        await setProgress(55, "分析关键画面");

        var descriptions = new List<MediaSegment>(frames.Count);
        var visionUnavailable = false;

        for (var index = 0; index < frames.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (visionUnavailable) break;

            try
            {
                var description = await modelClient.DescribeImageAsync(frames[index].Path, cancellationToken);
                if (string.IsNullOrWhiteSpace(description)) continue;
                descriptions.Add(new MediaSegment(frames[index].Start, description.Trim()));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // 视觉模型通常要么全能用要么全不能用；第一帧失败就不再打 N 次同样的请求。
                visionUnavailable = true;
                logger.LogWarning(exception,
                    "Vision model unavailable for {DocumentId}; keyframes stored without descriptions", file.Id);
            }

            if (index == 0 || (index + 1) % 5 == 0 || index == frames.Count - 1)
            {
                var progress = 55 + (int)(10d * (index + 1) / frames.Count);
                await setProgress(progress, "分析关键画面");
            }
        }

        if (visionUnavailable && descriptions.Count == 0)
            logger.LogInformation(
                "No keyframe descriptions for {DocumentId}; the video stays searchable by transcript only", file.Id);

        return descriptions;
    }

    /// <summary>
    /// 跑一次抽帧，返回"文件 + 时间点"。任何失败（滤镜不支持、编解码器异常）都只记 warning 并返回空，
    /// 由调用方决定是否退化——绝不能让抽帧失败把整段视频的转写一起带走。
    ///
    /// <para>
    /// <paramref name="filter"/> 是**滤镜链本身**，不包含 <c>-vf</c>：外置进程用 ArgumentList 逐个入参，
    /// 把 <c>"-vf ..."</c> 拼成一个字符串会变成 ffmpeg 不认识的单一选项。
    /// 单引号要保留在表达式里，它属于 filtergraph 语法（<c>gt(scene,0.25)</c> 的逗号不能当作分隔符）。
    /// </para>
    /// </summary>
    private async Task<List<(string Path, TimeSpan Start)>> TryExtractFramesAsync(
        QueuedDocument file,
        string ffmpegPath,
        string framesDirectory,
        MediaOptions media,
        string filter,
        CancellationToken cancellationToken)
    {
        var pattern = Path.Combine(framesDirectory, "frame-%05d.jpg");
        string standardError;
        try
        {
            standardError = await RunProcessAsync(ffmpegPath,
                ["-y", "-i", file.StoragePath, "-vf", filter, "-fps_mode", "vfr",
                    "-frames:v", media.MaxVideoFrames.ToString(CultureInfo.InvariantCulture), "-q:v", "5", pattern],
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Keyframe extraction failed for {DocumentId}", file.Id);
            return [];
        }

        var timestamps = ParseShowInfoTimes(standardError);
        var files = Directory.GetFiles(framesDirectory, "frame-*.jpg")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Take(media.MaxVideoFrames)
            .ToList();

        var result = new List<(string, TimeSpan)>(files.Count);
        for (var index = 0; index < files.Count; index++)
        {
            // showinfo 与输出文件一一对应；对不上时按采样间隔兜底，宁可略偏也不能没有时间点。
            var start = index < timestamps.Count
                ? timestamps[index]
                : TimeSpan.FromSeconds((index + 1) * media.FrameSampleIntervalSeconds);
            result.Add((files[index], start));
        }

        return result;
    }

    /// <summary>从 ffmpeg <c>showinfo</c> 的 stderr 里按顺序取出 <c>pts_time</c>。</summary>
    internal static IReadOnlyList<TimeSpan> ParseShowInfoTimes(string? standardError)
    {
        if (string.IsNullOrWhiteSpace(standardError)) return [];

        var times = new List<TimeSpan>();
        foreach (var line in standardError.Split('\n'))
        {
            var match = ShowInfoTimePattern.Match(line);
            if (!match.Success) continue;
            if (!double.TryParse(match.Groups["time"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                continue;
            if (value < 0 || double.IsNaN(value) || double.IsInfinity(value)) continue;
            times.Add(TimeSpan.FromSeconds(value));
        }

        return times;
    }

    private async Task<string> SummarizeVideoAsync(string source, CancellationToken cancellationToken)
    {
        var parts = SplitText(source, SummaryPartSize, 0);
        var partialSummaries = new List<string>(parts.Count);
        for (var index = 0; index < parts.Count; index++)
        {
            var summary = await modelClient.CompleteChatAsync(
                "你是视频知识库整理助手。根据给定的语音转写和关键画面描述，用中文准确提炼内容；不要补充原文没有的信息。",
                $"请总结这段视频内容，保留核心主题、关键步骤、结论和重要名词。片段 {index + 1}/{parts.Count}：\n\n{parts[index]}",
                cancellationToken);
            partialSummaries.Add(summary.Trim());
        }

        if (partialSummaries.Count == 1) return partialSummaries[0];
        return await modelClient.CompleteChatAsync(
            "你是视频知识库整理助手。请把同一视频的分段摘要合并为一份完整、去重、结构清楚的中文摘要，不要臆测。",
            string.Join("\n\n", partialSummaries.Select((summary, index) => $"分段摘要 {index + 1}：\n{summary}")),
            cancellationToken);
    }

    private static string FormatTranscript(IReadOnlyList<WhisperTranscriptionSegment> segments) =>
        string.Join("\n", segments.Select(segment =>
            $"[{MediaTimeline.FormatTime(segment.Start)}-{MediaTimeline.FormatTime(segment.End)}] {segment.Text}"));

    private static string FormatTime(TimeSpan time) => MediaTimeline.FormatTime(time);

    /// <summary>
    /// 定位 ffmpeg。
    ///
    /// <para>
    /// 优先用配置的路径；配置为空或文件不存在时按当前平台自动找
    /// （<c>ExternalTools/ffmpeg/{rid}/ffmpeg[.exe]</c> 等）；
    /// 最后回落到裸命令 <c>ffmpeg</c> 交给 PATH —— 容器镜像里 ffmpeg 通常由包管理器安装，
    /// 没必要再随包分发一份 100 MB 的副本。
    /// </para>
    /// </summary>
    private string GetFfmpegPath(string ffmpegPath)
    {
        var resolved = PlatformRuntime.ResolveTool(
            environment.ContentRootPath, ffmpegPath, "ExternalTools/ffmpeg", "ffmpeg");
        if (resolved is not null)
        {
            // Unix 上从 zip/tar 解出来或跨平台复制的 ffmpeg 会丢 +x，
            // 表现只是一句 "Permission denied"，看不出是权限问题。Windows 上是空操作。
            PlatformRuntime.EnsureExecutable(resolved);
            return resolved;
        }

        // 明确配置了一个不存在的绝对/相对路径时按原值返回，让真正的启动失败带上原始配置，
        // 而不是被静默改成 PATH 查找。
        if (!string.IsNullOrWhiteSpace(ffmpegPath)
            && (Path.IsPathRooted(ffmpegPath) || ffmpegPath.Contains('/') || ffmpegPath.Contains('\\')))
        {
            return PlatformRuntime.ToAbsolute(environment.ContentRootPath, ffmpegPath);
        }

        return PlatformRuntime.WithSuffix("ffmpeg");
    }

    /// <summary>跑一个外部进程并返回它的 stderr（抽帧时需要从 showinfo 里读时间点）。</summary>
    private static async Task<string> RunProcessAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start media processor '{executable}'.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException($"Media processor '{executable}' was not found or could not start.", exception);
        }

        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        var error = await standardError;
        _ = await standardOutput;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Media processor '{executable}' exited with {process.ExitCode}: {Tail(error)}");
        return error;
    }

    private static List<string> SplitIntoChunks(string text) => SplitText(text, ChunkSize, ChunkOverlap);

    /// <summary>
    /// 按字符数切片，并尽量切在句子边界上。
    ///
    /// <para>
    /// 切点与回退起点都不能落在代理对（emoji、CJK 扩展区汉字）中间：半对代理项无法被严格 UTF-8 编码，
    /// 会让 <c>PublishChunksAsync</c> 的写库事务直接失败，表现为「资料解析失败」且永远重试不过。
    /// </para>
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <param name="chunkSize">单个切片的字符数上限。</param>
    /// <param name="overlap">相邻切片的重叠字符数。</param>
    /// <returns>切片列表；空文本返回空列表。</returns>
    internal static List<string> SplitText(string text, int chunkSize, int overlap)
    {
        var chunks = new List<string>();
        var remaining = text.Trim();
        while (remaining.Length > 0)
        {
            var length = Math.Min(chunkSize, remaining.Length);
            if (length < remaining.Length)
            {
                var boundary = remaining.LastIndexOfAny(['\n', '。', '！', '？', '.', '!', '?', ' '], length - 1, Math.Min(length, 300));
                if (boundary > chunkSize / 2) length = boundary + 1;

                if (length > 1 && char.IsHighSurrogate(remaining[length - 1])) length--;
            }

            var chunk = remaining[..length].Trim();
            if (chunk.Length > 0) chunks.Add(chunk);
            if (length >= remaining.Length) break;

            var next = Math.Max(1, length - overlap);
            // 回退起点落在低代理项上时，说明它跟前一个字符构成代理对，整体后移/前移一格。
            if (next < remaining.Length && char.IsLowSurrogate(remaining[next]))
                next = next == 1 ? 2 : next - 1;
            if (next >= remaining.Length) break;

            remaining = remaining[next..].TrimStart();
        }

        return chunks;
    }

    private sealed record VideoContent(
        IReadOnlyList<WhisperTranscriptionSegment> Transcript,
        IReadOnlyList<MediaSegment> Frames);

    /// <summary>
    /// 取 stderr 的**尾部**：ffmpeg/whisper 把版本号、编译器参数、库列表全打在开头，
    /// 真正的原因永远在最后几行。截前面 500 个字符只会让人看到一屏横幅而看不到错误。
    /// </summary>
    private static string Tail(string text) => text.Length > 800 ? "…" + text[^800..] : text;

    private static async Task<string> ComputeFileHashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ComputeSha256(string text) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
