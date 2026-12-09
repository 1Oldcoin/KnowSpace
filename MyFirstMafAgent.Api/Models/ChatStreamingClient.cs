using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MyFirstMafAgent.Api.Agents.Tooling;
using MyFirstMafAgent.Api.Application.Settings;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Models;

/// <summary>
/// OpenAI 兼容的 <c>chat/completions</c> 流式调用。
///
/// <para>
/// 单独拆成一个文件：流式解析是 pull 模型（<see cref="IAsyncEnumerable{T}"/>），
/// 与其余一次性请求的写法差别很大，混在同一个类里会让人误以为它们共享错误处理。
/// </para>
/// </summary>
public sealed class ChatStreamingClient(
    HttpClient httpClient,
    ILogger<ChatStreamingClient> logger)
{
    /// <summary>
    /// 逐块吐出增量文本。调用方负责在处理完或取消时停止枚举（枚举结束即释放连接）。
    /// </summary>
    /// <param name="settings">模型端点配置。</param>
    /// <param name="systemPrompt">系统提示词。</param>
    /// <param name="userPrompt">用户提示词。</param>
    /// <param name="cancellationToken">取消标记；用户点「停止生成」时由端点中止。</param>
    /// <returns>增量文本序列。</returns>
    /// <exception cref="InvalidOperationException">端点/模型未配置。</exception>
    /// <exception cref="HttpRequestException">上游返回非 2xx。</exception>
    public async IAsyncEnumerable<string> StreamAsync(
        ModelEndpointOptions settings,
        string systemPrompt,
        string userPrompt,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Endpoint) || string.IsNullOrWhiteSpace(settings.Model))
            throw new InvalidOperationException("The selected LLM endpoint and model must be configured.");

        var payload = new Dictionary<string, object?>
        {
            ["model"] = settings.Model,
            ["messages"] = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            },
            ["temperature"] = 0.7,
            ["stream"] = true
        };

        var url = new Uri(settings.Endpoint.TrimEnd('/') + "/chat/completions");
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        // 与一次性调用共用同一套授权判定：公网端点缺密钥直接给出中文原因，而不是等远端回 401。
        ModelEndpointAuthorization.Apply(
            request,
            url,
            settings.ApiKey,
            missingSetting: "所选模型端点的 ApiKey（Llm:Online:ApiKey 或 Llm:Local:ApiKey）",
            remedy: "在「设置 → AI 聊天模型」里补上密钥后重试。");
        request.Content = JsonContent.Create(payload);

        // ResponseHeadersRead：不等整个响应体落地，否则「流式」只是把一次性响应切成了小段。
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Streaming chat failed: {Status} {Body}", (int)response.StatusCode, Truncate(body, 400));
            throw new HttpRequestException(
                $"模型流式调用失败（HTTP {(int)response.StatusCode}）：{Truncate(body, 200)}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;

            // SSE：只关心 data: 行，注释行（: ping）与 event: 行都不影响增量文本。
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;

            var delta = TryReadDelta(data);
            if (!string.IsNullOrEmpty(delta)) yield return delta;
        }
    }

    /// <summary>
    /// 从一帧 JSON 里取 <c>choices[0].delta.content</c>。
    /// 部分兼容实现会返回没有 choices 的帧（例如错误提示），这里当作空增量跳过。
    /// </summary>
    /// <param name="data">去掉 <c>data:</c> 前缀后的 JSON 文本。</param>
    /// <returns>增量文本；没有内容时返回 null。</returns>
    private string? TryReadDelta(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            if (!json.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;
            if (!choices[0].TryGetProperty("delta", out var delta)) return null;
            return delta.TryGetProperty("content", out var content) ? content.GetString() : null;
        }
        catch (JsonException exception)
        {
            // 上游偶尔会插一帧非 JSON 的调试输出；丢掉它比中断整段回答更合理。
            logger.LogDebug(exception, "Ignoring a non-JSON streaming frame");
            return null;
        }
    }

    /// <summary>截断日志里的上游响应体，避免把整段错误内容写进日志。</summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
