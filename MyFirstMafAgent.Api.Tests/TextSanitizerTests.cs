using System.Text;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Documents;
using MyFirstMafAgent.Api.Persistence;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 知识库切片发布的编码与版本号回归。
///
/// <para>
/// 两个真实故障：
/// 1. 切片边界切在代理对中间 → 孤立代理项 → Npgsql 严格 UTF-8 编码抛异常，
///    资料永远发布失败（<c>kb_documents.error</c> 里是 "Unable to translate Unicode character"）；
/// 2. 版本号只按 <c>kb_documents.content_version</c> 递增 → 撞上
///    <c>ux_kb_document_versions_document_version</c>，每次重试都报 23505。
/// </para>
/// </summary>
public sealed class TextSanitizerTests
{
    /// <summary>严格 UTF-8 往返：孤立代理项无法往返，正是 Npgsql 拒绝它们的原因。</summary>
    private static bool CanRoundTripUtf8(string value)
    {
        try
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetBytes(value);
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes) == value;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [Fact]
    public void Removes_lone_high_surrogate()
    {
        var text = "前\uD83D后";

        var sanitized = TextSanitizer.RemoveLoneSurrogates(text);

        Assert.Equal("前\uFFFD后", sanitized);
        Assert.True(CanRoundTripUtf8(sanitized));
    }

    [Fact]
    public void Removes_lone_low_surrogate()
    {
        // 真实报错里的字符：\uDF3B 是落单的低代理项。
        var text = "前\uDF3B后";

        var sanitized = TextSanitizer.RemoveLoneSurrogates(text);

        Assert.Equal("前\uFFFD后", sanitized);
        Assert.True(CanRoundTripUtf8(sanitized));
    }

    [Fact]
    public void Keeps_valid_surrogate_pairs()
    {
        var text = "修仙\uD842\uDFB7门";   // 𠮷：CJK 扩展区汉字，小说里很常见

        var sanitized = TextSanitizer.RemoveLoneSurrogates(text);

        Assert.Equal(text, sanitized);
        Assert.True(CanRoundTripUtf8(sanitized));
    }

    [Fact]
    public void Returns_same_instance_when_text_is_clean()
    {
        const string text = "没有代理项的中文文本";

        Assert.Same(text, TextSanitizer.RemoveLoneSurrogates(text));
        Assert.False(TextSanitizer.ContainsLoneSurrogate(text));
        Assert.True(TextSanitizer.ContainsLoneSurrogate("坏\uDF3B文本"));
    }

    /// <summary>
    /// 切片不得产生孤立代理项：每个切片都必须能严格往返 UTF-8。
    /// 构造方式让朴素按字符切分一定落在代理对中间。
    /// </summary>
    [Fact]
    public void SplitText_never_splits_surrogate_pairs()
    {
        var builder = new StringBuilder();
        for (var index = 0; index < 400; index++)
        {
            builder.Append("修仙\uD842\uDFB7");
        }

        var text = builder.ToString();
        var chunks = KnowledgeIngestionService.SplitText(text, chunkSize: 401, overlap: 37);

        Assert.NotEmpty(chunks);
        foreach (var chunk in chunks)
        {
            Assert.False(TextSanitizer.ContainsLoneSurrogate(chunk));
            Assert.True(CanRoundTripUtf8(chunk), $"切片无法通过严格 UTF-8 编码：{chunk}");
        }
    }

    [Fact]
    public void NextContentVersion_ignores_versions_already_in_version_table()
    {
        // 资料表说 0，但版本表已有 version 1（历史失败留下的行）：下一版必须是 2。
        Assert.Equal(2, KnowledgeBaseStore.NextContentVersion(0, [1]));
        Assert.Equal(3, KnowledgeBaseStore.NextContentVersion(2, [1, 2]));
        Assert.Equal(1, KnowledgeBaseStore.NextContentVersion(0, []));
        Assert.Equal(5, KnowledgeBaseStore.NextContentVersion(4, [1, 2, 3]));
    }

    /// <summary>
    /// Unicode 非字符能写入 PostgreSQL，却会让 ICU 归一化抛 ArgumentException，
    /// 向量模型的 <c>BertNormalizer</c> 因此失败，索引重放的检查点永远前进不了。
    /// 实测触发字符：U+FDE2（Arabic Presentation Forms 区的非字符）。
    /// </summary>
    [Fact]
    public void Replaces_unicode_non_characters()
    {
        var text = "前\uFDE2后\uFFFF尾";

        var sanitized = TextSanitizer.RemoveUnsafeCodePoints(text);

        Assert.Equal("前\uFFFD后\uFFFD尾", sanitized);
        Assert.False(TextSanitizer.ContainsUnsafeCodePoint(sanitized));
    }

    [Fact]
    public void Replaces_non_character_inside_surrogate_pair()
    {
        // U+1FFFE：补充平面上的非字符，UTF-16 里是一对代理项。
        var nonCharacter = char.ConvertFromUtf32(0x1FFFE);
        var text = $"前{nonCharacter}后";

        var sanitized = TextSanitizer.RemoveUnsafeCodePoints(text);

        Assert.Equal("前\uFFFD后", sanitized);
    }

    [Fact]
    public void RemoveUnsafeCodePoints_keeps_clean_text_instance()
    {
        const string text = "修仙\uD842\uDFB7门，正文一切正常。";

        Assert.Same(text, TextSanitizer.RemoveUnsafeCodePoints(text));
        Assert.False(TextSanitizer.ContainsUnsafeCodePoint(text));
        Assert.True(TextSanitizer.ContainsUnsafeCodePoint("坏\uFDE2文本"));
    }
}
