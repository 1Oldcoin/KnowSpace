using System.Text;
using MyFirstMafAgent.Api.Documents;

namespace MyFirstMafAgent.Api.Tests;

public sealed class PlainTextDecoderTests
{
    /// <summary>同时包含中文与英文的样例文本，覆盖 GBK/GB18030 与 UTF-8 的差异。</summary>
    private const string Sample = "剑烛大荒 第一章：少年";

    /// <summary>注册代码页提供程序，测试构造 GB18030 字节时需要。</summary>
    static PlainTextDecoderTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public void Decodes_utf8_without_bom()
    {
        Assert.Equal(Sample, PlainTextDecoder.Decode(Encoding.UTF8.GetBytes(Sample)));
    }

    [Fact]
    public void Decodes_utf8_with_bom_and_strips_it()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Sample)).ToArray();

        Assert.Equal(Sample, PlainTextDecoder.Decode(bytes));
    }

    [Fact]
    public void Decodes_utf16_little_endian_with_bom()
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Sample)).ToArray();

        Assert.Equal(Sample, PlainTextDecoder.Decode(bytes));
    }

    [Fact]
    public void Decodes_utf16_big_endian_with_bom()
    {
        var bytes = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes(Sample)).ToArray();

        Assert.Equal(Sample, PlainTextDecoder.Decode(bytes));
    }

    [Fact]
    public void Falls_back_to_gb18030_when_bytes_are_not_valid_utf8()
    {
        var bytes = Encoding.GetEncoding("GB18030").GetBytes(Sample);

        // 先确认这组字节在严格 UTF-8 下确实非法，避免测试退化成“碰巧也能解”。
        Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(bytes));
        Assert.Equal(Sample, PlainTextDecoder.Decode(bytes));
    }

    [Fact]
    public void Returns_empty_for_empty_input()
    {
        Assert.Equal(string.Empty, PlainTextDecoder.Decode([]));
    }
}
