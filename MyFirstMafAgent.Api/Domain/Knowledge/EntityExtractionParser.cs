using System.Text.Json;

namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 把模型返回的实体列表解析成候选实体。
///
/// <para>
/// 全部是纯逻辑，所以"模型胡说了什么"可以逐条钉住：带 Markdown 围栏、
/// 只给一个对象不给数组、字段名大小写不同、同一个名字出现两次、名字是空串、
/// 别名给成字符串而不是数组——这些都不该让整次抽取失败，只该让那一条被丢掉。
/// </para>
///
/// <para>
/// 刻意<b>不信任</b>模型给出的任何统计：出现次数、重要度、关系强度一律重算。
/// 模型只负责"这段文字里提到了哪些概念"。
/// </para>
/// </summary>
public static class EntityExtractionParser
{
    /// <summary>
    /// 解析模型输出。
    /// </summary>
    /// <param name="modelText">模型返回的原始文本。</param>
    /// <returns>候选实体（已按归一化名字去重，同一名字合并别名并取第一个证据片段）。</returns>
    public static IReadOnlyList<EntityCandidate> Parse(string? modelText)
    {
        var items = ExtractItems(modelText);
        if (items.Count == 0) return [];

        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        var candidates = new List<EntityCandidate>();

        foreach (var item in items)
        {
            var display = EntityNames.ToDisplayName(ReadString(item, "name") ?? ReadString(item, "title"));
            var normalized = EntityNames.Normalize(display);
            if (normalized is null) continue; // 太短、太长、没有字母或汉字：直接丢

            var kind = ReadString(item, "kind") ?? ReadString(item, "type") ?? ReadString(item, "category");
            var aliases = ReadAliases(item);
            var snippet = EntityNames.TruncateSnippet(ReadString(item, "snippet") ?? ReadString(item, "evidence"));

            if (byName.TryGetValue(normalized, out var existingIndex))
            {
                // 同一名字出现两次：合并别名，保留先出现的证据片段（第一条通常最贴题）。
                var existing = candidates[existingIndex];
                var merged = new List<string>(existing.Aliases);
                foreach (var alias in aliases)
                {
                    if (!merged.Contains(alias, StringComparer.OrdinalIgnoreCase)) merged.Add(alias);
                }

                candidates[existingIndex] = existing with
                {
                    Aliases = merged,
                    Snippet = existing.Snippet ?? snippet,
                };
                continue;
            }

            byName[normalized] = candidates.Count;
            candidates.Add(new EntityCandidate(display!, kind, aliases, snippet));
        }

        return candidates;
    }

    /// <summary>
    /// 从模型输出里摸出对象数组。
    ///
    /// <para>
    /// 顺序：先直接解析 → 再去掉 Markdown 围栏 → 再尝试从第一个 <c>[</c> 到最后一个 <c>]</c> 截取 →
    /// 最后尝试把整个对象当 <c>{"entities":[...]}</c> 读。真实模型这几种都会吐。
    /// </para>
    /// </summary>
    /// <param name="modelText">模型输出。</param>
    /// <returns>对象元素列表；完全无法解析时返回空列表。</returns>
    private static IReadOnlyList<JsonElement> ExtractItems(string? modelText)
    {
        if (string.IsNullOrWhiteSpace(modelText)) return [];

        var text = modelText.Trim().Trim('`').Trim();
        if (text.StartsWith("json", StringComparison.OrdinalIgnoreCase))
            text = text[4..].TrimStart();

        // 从候选文本里逐个尝试：完整解析 → 截取数组 → 截取对象。
        foreach (var candidate in Candidates(text))
        {
            if (TryReadItems(candidate, out var items) && items.Count > 0) return items;
        }

        return [];
    }

    /// <summary>生成若干"可能是 JSON"的文本片段，按可能性从高到低。</summary>
    /// <param name="text">已去掉围栏的文本。</param>
    /// <returns>候选片段。</returns>
    private static IEnumerable<string> Candidates(string text)
    {
        yield return text;

        var arrayStart = text.IndexOf('[');
        var arrayEnd = text.LastIndexOf(']');
        if (arrayStart >= 0 && arrayEnd > arrayStart) yield return text[arrayStart..(arrayEnd + 1)];

        var objectStart = text.IndexOf('{');
        var objectEnd = text.LastIndexOf('}');
        if (objectStart >= 0 && objectEnd > objectStart) yield return text[objectStart..(objectEnd + 1)];
    }

    /// <summary>把一段文本读成对象数组。</summary>
    /// <param name="text">候选文本。</param>
    /// <param name="items">读到的元素。</param>
    /// <returns>是否成功读到至少一个对象。</returns>
    private static bool TryReadItems(string text, out IReadOnlyList<JsonElement> items)
    {
        items = [];
        try
        {
            using var document = JsonDocument.Parse(text);
            return TryReadItems(document.RootElement, out items);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>从 JSON 根节点读对象数组，兼容裸数组与 <c>{"entities":[...]}</c> / <c>{"items":[...]}</c>。</summary>
    /// <param name="root">根节点。</param>
    /// <param name="items">读到的元素。</param>
    /// <returns>是否读到数组。</returns>
    private static bool TryReadItems(JsonElement root, out IReadOnlyList<JsonElement> items)
    {
        items = [];

        if (root.ValueKind == JsonValueKind.Array)
        {
            // 复制一份：JsonDocument 会被释放，元素不能挂在它上面。
            items = root.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(item => item.Clone()).ToList();
            return true;
        }

        if (root.ValueKind != JsonValueKind.Object) return false;

        foreach (var key in new[] { "entities", "items", "results", "data", "concepts" })
        {
            if (!root.TryGetProperty(key, out var value)) continue;
            if (value.ValueKind != JsonValueKind.Array) continue;
            items = value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(item => item.Clone()).ToList();
            return true;
        }

        return false;
    }

    /// <summary>读一个字符串属性（大小写不敏感）；没有或不是字符串时返回 null。</summary>
    /// <param name="item">对象。</param>
    /// <param name="name">属性名。</param>
    /// <returns>字符串值。</returns>
    private static string? ReadString(JsonElement item, string name)
    {
        if (!TryGetProperty(item, name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>读别名：支持字符串数组，也支持单个字符串（逗号/顿号分隔）。</summary>
    /// <param name="item">对象。</param>
    /// <returns>别名列表（已截断到上限）。</returns>
    private static IReadOnlyList<string> ReadAliases(JsonElement item)
    {
        if (!TryGetProperty(item, "aliases", out var value) && !TryGetProperty(item, "alias", out value)) return [];

        var aliases = new List<string>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String) continue;
                var alias = EntityNames.ToDisplayName(element.GetString());
                if (alias is not null) aliases.Add(alias);
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var raw = value.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (var part in raw.Split([',', '，', '、', ';', '；', '/', '|'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var alias = EntityNames.ToDisplayName(part);
                    if (alias is not null) aliases.Add(alias);
                }
            }
        }

        return aliases.Count <= EntityLimits.MaxAliases ? aliases : aliases.Take(EntityLimits.MaxAliases).ToList();
    }

    /// <summary>大小写不敏感地取属性：模型经常把 <c>Name</c> 写成 <c>name</c> 或反过来。</summary>
    /// <param name="item">对象。</param>
    /// <param name="name">属性名。</param>
    /// <param name="value">属性值。</param>
    /// <returns>是否找到。</returns>
    private static bool TryGetProperty(JsonElement item, string name, out JsonElement value)
    {
        foreach (var property in item.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }

        value = default;
        return false;
    }
}
