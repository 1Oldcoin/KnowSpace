using System.Text;

namespace MyFirstMafAgent.Api.Documents;

/// <summary>
/// TXT/MD 纯文本资料的编码识别与解码。
///
/// <para>
/// Windows 下下载的中文 TXT 常见 GBK/GB18030 编码。直接使用 <c>File.ReadAllTextAsync</c> 会按 UTF-8
/// 解码并把非法字节替换成 U+FFFD，原文阅读器因此整篇变成乱码（原文件下载不受影响，因为返回的是原始字节）。
/// 这里按 BOM（UTF-8/UTF-16/UTF-32）、严格 UTF-8 校验、GB18030 回退的顺序解码，与
/// <see cref="HtmlTextExtractor"/> 和本机文件工具的口径保持一致。
/// </para>
/// </summary>
public static class PlainTextDecoder
{
    /// <summary>严格 UTF-8 解码器：非法字节直接抛异常，用于判断是否需要回退 GB18030。</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>注册代码页编码提供程序，确保 GB18030 在任意宿主上可用。</summary>
    static PlainTextDecoder() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>按 BOM 与严格 UTF-8 校验结果解码纯文本字节。</summary>
    /// <param name="bytes">原始文件字节。</param>
    /// <returns>解码后的文本；空输入返回空字符串。</returns>
    public static string Decode(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0) return string.Empty;

        // UTF-32 的 BOM 以 UTF-16 的 BOM 开头，必须先判断。
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, bytes.Length - 4);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            StrictUtf8.GetCharCount(bytes);
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }
}
