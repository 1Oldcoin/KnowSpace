using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Models;

/// <summary>单个 ONNX 向量模型的运行参数；每个向量规格持有独立实例。</summary>
/// <param name="ModelDirectory">模型目录；可以是绝对路径，也可以是相对内容根（或程序目录）的相对路径。</param>
/// <param name="Dimensions">期望的向量维度，必须与模型 last_hidden_state 的隐藏维度一致。</param>
/// <param name="MaxSequenceLength">最大序列长度，超出部分会被截断。</param>
/// <param name="IntraOpNumThreads">ONNX 推理线程数；0 表示交给运行时默认。</param>
/// <param name="ContentRootPath">
/// 应用内容根目录，用于解析相对 <paramref name="ModelDirectory"/>。
/// <para>
/// 为什么不能只用 <see cref="AppContext.BaseDirectory"/>：<c>ExternalTools</c> 不再随每次构建复制到
/// <c>bin</c>（那是每个配置、每个引用项目各一份，白占约 1.8 GB），开发运行时模型只在源代码目录里。
/// 发布产物里内容根与程序目录是同一个位置，先找内容根不影响已发布行为。
/// </para>
/// </param>
public sealed record LocalOnnxEmbeddingSettings(
    string ModelDirectory,
    int Dimensions,
    int MaxSequenceLength,
    int IntraOpNumThreads,
    string? ContentRootPath = null);

public sealed class LocalOnnxEmbeddingService(LocalOnnxEmbeddingSettings settings) : IEmbeddingGenerator, IDisposable
{
    private readonly SemaphoreSlim inferenceLock = new(1, 1);
    private InferenceSession? session;
    private BertTokenizer? tokenizer;
    private int separatorTokenId;

    public async Task<float[]> CreateEmbeddingAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Embedding input cannot be empty.", nameof(text));

        // BertNormalizer 内部会用 ICU 做归一化，遇到 Unicode 非字符（例如 PDF/字体带进来的 U+FDE2）
        // 或孤立代理项直接抛 ArgumentException。不清洗的话，一条脏切片会让索引重放的检查点永远前进不了，
        // 每 2 秒重算整篇资料的向量，CPU 被长期打满（2026-11-28 实机故障）。
        text = TextSanitizer.RemoveUnsafeCodePoints(text);

        await inferenceLock.WaitAsync(cancellationToken);
        try
        {
            EnsureInitialized();
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() => Embed(text), cancellationToken);
        }
        finally
        {
            inferenceLock.Release();
        }
    }

    private void EnsureInitialized()
    {
        if (session is not null) return;

        var options = settings;
        var modelDirectory = ResolveModelDirectory(options.ModelDirectory, options.ContentRootPath);
        var modelPath = Path.Combine(modelDirectory, "model.onnx");
        var tokenizerPath = Path.Combine(modelDirectory, "tokenizer.json");
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("The local embedding ONNX model was not found.", modelPath);
        if (!File.Exists(tokenizerPath))
            throw new FileNotFoundException("The local embedding tokenizer was not found.", tokenizerPath);

        tokenizer = CreateTokenizer(tokenizerPath, out separatorTokenId);
        using var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        if (options.IntraOpNumThreads > 0) sessionOptions.IntraOpNumThreads = options.IntraOpNumThreads;
        var loadedSession = new InferenceSession(modelPath, sessionOptions);
        if (!loadedSession.OutputMetadata.TryGetValue("last_hidden_state", out var output)
            || output.Dimensions[^1] != options.Dimensions)
        {
            loadedSession.Dispose();
            throw new InvalidDataException($"The ONNX model output dimension does not match Embedding:Dimensions ({options.Dimensions}).");
        }
        session = loadedSession;
    }

    /// <summary>
    /// 解析模型目录：绝对路径直接使用；相对路径先按内容根找，找不到再回退到程序目录。
    /// <para>
    /// 发布产物里两者相同；开发时内容根是源代码目录（只有那里有 ExternalTools），
    /// 程序目录是 bin（构建不再复制模型）。回退顺序保证两种布局都能工作。
    /// </para>
    /// </summary>
    /// <param name="configured">配置的模型目录。</param>
    /// <param name="contentRoot">内容根目录；可为空。</param>
    private static string ResolveModelDirectory(string configured, string? contentRoot)
    {
        if (Path.IsPathRooted(configured)) return configured;

        if (!string.IsNullOrWhiteSpace(contentRoot))
        {
            var fromContentRoot = Path.GetFullPath(Path.Combine(contentRoot, configured));
            if (Directory.Exists(fromContentRoot)) return fromContentRoot;
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configured));
    }

    /// <summary>读取 ONNX 模型 last_hidden_state 的隐藏维度，用于导入时自动识别向量维度。</summary>
    public static int ReadOutputDimensions(string modelPath)
    {
        using var session = new InferenceSession(modelPath);
        EnsureBertInputs(session);
        if (!session.OutputMetadata.TryGetValue("last_hidden_state", out var output) || output.Dimensions.Length < 2)
            throw new InvalidDataException("The ONNX model does not expose a 2-D 'last_hidden_state' output.");

        var dimensions = output.Dimensions[^1];
        if (dimensions <= 0)
            throw new InvalidDataException("The ONNX model reports an unknown hidden dimension.");
        return dimensions;
    }

    /// <summary>校验 tokenizer.json 是否为受支持的 BERT WordPiece 词表。</summary>
    public static void ValidateTokenizerFile(string tokenizerPath) => CreateTokenizer(tokenizerPath, out _);

    private static void EnsureBertInputs(InferenceSession session)
    {
        if (!session.InputMetadata.Keys.ToHashSet(StringComparer.Ordinal).IsSupersetOf(
                ["input_ids", "attention_mask", "token_type_ids"]))
        {
            throw new InvalidDataException("The ONNX model is missing one or more required BERT inputs.");
        }
    }

    private float[] Embed(string text)
    {
        var options = settings;
        var tokenIds = tokenizer!.EncodeToIds(text).Select(static id => (long)id).ToArray();
        if (tokenIds.Length > options.MaxSequenceLength)
        {
            Array.Resize(ref tokenIds, options.MaxSequenceLength);
            tokenIds[^1] = separatorTokenId;
        }

        var sequenceLength = tokenIds.Length;
        var attentionMask = Enumerable.Repeat(1L, sequenceLength).ToArray();
        var tokenTypeIds = new long[sequenceLength];
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(tokenIds, [1, sequenceLength])),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, [1, sequenceLength])),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, [1, sequenceLength]))
        };

        using var outputs = session!.Run(inputs);
        var hiddenStates = outputs.Single(output => output.Name == "last_hidden_state").AsTensor<float>().ToArray();
        var embedding = new float[options.Dimensions];
        for (var tokenIndex = 0; tokenIndex < sequenceLength; tokenIndex++)
        {
            var offset = tokenIndex * options.Dimensions;
            for (var dimension = 0; dimension < embedding.Length; dimension++)
                embedding[dimension] += hiddenStates[offset + dimension];
        }

        var inverseTokenCount = 1f / sequenceLength;
        var squaredNorm = 0f;
        for (var dimension = 0; dimension < embedding.Length; dimension++)
        {
            embedding[dimension] *= inverseTokenCount;
            squaredNorm += embedding[dimension] * embedding[dimension];
        }

        var norm = MathF.Sqrt(squaredNorm);
        if (norm <= 0f) throw new InvalidOperationException("The embedding model returned a zero vector.");
        for (var dimension = 0; dimension < embedding.Length; dimension++)
            embedding[dimension] /= norm;
        return embedding;
    }

    private static BertTokenizer CreateTokenizer(string tokenizerPath, out int separatorTokenId)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(tokenizerPath));
        var model = document.RootElement.GetProperty("model");
        if (model.GetProperty("type").GetString() != "WordPiece")
            throw new InvalidDataException("The local embedding tokenizer must use the BERT WordPiece model.");

        var vocabulary = model.GetProperty("vocab")
            .EnumerateObject()
            .Select(property => (Token: property.Name, Id: property.Value.GetInt32()))
            .OrderBy(entry => entry.Id)
            .ToArray();
        if (vocabulary.Length == 0 || vocabulary.Where((entry, index) => entry.Id != index).Any())
            throw new InvalidDataException("The BERT tokenizer vocabulary must contain contiguous token IDs starting at zero.");

        separatorTokenId = vocabulary.Single(entry => entry.Token == "[SEP]").Id;
        var vocabText = string.Join('\n', vocabulary.Select(entry => entry.Token)) + "\n";
        using var vocabStream = new MemoryStream(Encoding.UTF8.GetBytes(vocabText));
        return BertTokenizer.Create(vocabStream, new BertOptions
        {
            LowerCaseBeforeTokenization = false,
            ApplyBasicTokenization = true,
            IndividuallyTokenizeCjk = true,
            RemoveNonSpacingMarks = false,
            ClassificationToken = "[CLS]",
            SeparatorToken = "[SEP]",
            PaddingToken = "[PAD]",
            MaskingToken = "[MASK]"
        });
    }

    public void Dispose()
    {
        session?.Dispose();
        inferenceLock.Dispose();
    }
}
