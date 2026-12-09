using System.Globalization;
using System.Text.Json;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 把模型返回的 JSON 文本解析成待办草稿。
///
/// <para>
/// 全部是纯逻辑（不碰数据库、不碰网络），因此可以用单测把「模型胡说了什么」逐条钉住：
/// 模型给 <c>08：20</c>、给 <c>8:20-9:20</c>、漏 <c>repeatMode</c>、给已过去的日期——
/// 这些都不该让整批失败，只该让<b>那一条</b>变成可读的错误。
/// </para>
///
/// <para>
/// 刻意不信任模型给出的任何派生值：下一次提醒时刻一律用
/// <see cref="TodoOccurrenceCalculator"/> 重算，模型只说"什么时候、重复不重复"。
/// </para>
/// </summary>
public static class TodoDraftParser
{
    /// <summary>单批上限。超过就让用户分批——一次弹 500 条通知没人受得了。</summary>
    public const int MaxDrafts = 200;

    /// <summary>时刻格式：24 小时制两位补零。</summary>
    private const string TimeFormat = "HH:mm";

    /// <summary>日期格式：ISO 8601 日期部分。</summary>
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>
    /// 解析模型输出。
    /// </summary>
    /// <param name="modelText">模型返回的原始文本（可能带 ```json 围栏或解释文字）。</param>
    /// <param name="existing">已有待办，用于重复检测；可为空集合。</param>
    /// <param name="zone">用于把墙钟换算成瞬时的时区。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>草稿列表；模型输出里一条都抽不出来时返回空列表。</returns>
    public static IReadOnlyList<TodoDraft> Parse(
        string modelText,
        IReadOnlyList<TodoItem> existing,
        TimeZoneInfo zone,
        DateTimeOffset now)
    {
        var items = ExtractItems(modelText);
        if (items.Count == 0) return Array.Empty<TodoDraft>();

        var truncated = items.Count > MaxDrafts;
        if (truncated) items = items.Take(MaxDrafts).ToList();

        var drafts = new List<TodoDraft>(items.Count);
        // 本批内部也去重：模型常把同一节课拆成两行（"英语课" + "英语"）。
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < items.Count; index++)
        {
            drafts.Add(Build(index, items[index], existing, seen, zone, now));
        }

        if (truncated)
        {
            drafts[^1] = drafts[^1] with
            {
                Warnings = [.. drafts[^1].Warnings, $"一次最多解析 {MaxDrafts} 条，其余已忽略，请分批提交。"]
            };
        }

        return drafts;
    }

    /// <summary>
    /// 从模型输出里取出 JSON 数组。容忍 Markdown 围栏、前后解释文字，以及外层包了对象的写法
    /// （<c>{ "todos": [...] }</c>）。
    /// </summary>
    /// <param name="modelText">模型原始输出。</param>
    /// <returns>每个元素是待办候选的 JSON 元素列表。</returns>
    private static IReadOnlyList<JsonElement> ExtractItems(string modelText)
    {
        if (string.IsNullOrWhiteSpace(modelText)) return Array.Empty<JsonElement>();

        var arrayStart = modelText.IndexOf('[');
        var objectStart = modelText.IndexOf('{');

        // 优先当数组解析：模型给 `[ {...}, {...} ]` 是最常见的形状。
        if (arrayStart >= 0 && (objectStart < 0 || arrayStart < objectStart))
        {
            var arrayEnd = modelText.LastIndexOf(']');
            if (arrayEnd <= arrayStart) return Array.Empty<JsonElement>();
            return ParseArray(modelText[arrayStart..(arrayEnd + 1)]);
        }

        if (objectStart < 0) return Array.Empty<JsonElement>();
        var objectEnd = modelText.LastIndexOf('}');
        if (objectEnd <= objectStart) return Array.Empty<JsonElement>();

        // 外层是对象时，从常见字段名里找数组。
        try
        {
            using var document = JsonDocument.Parse(modelText[objectStart..(objectEnd + 1)]);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Array.Empty<JsonElement>();

            foreach (var name in new[] { "todos", "items", "drafts", "list" })
            {
                if (document.RootElement.TryGetProperty(name, out var array)
                    && array.ValueKind == JsonValueKind.Array)
                {
                    return array.EnumerateArray().Select(element => element.Clone()).ToList();
                }
            }

            return Array.Empty<JsonElement>();
        }
        catch (JsonException)
        {
            // 模型偶尔输出截断的 JSON：当作"没解析出来"，由上层提示重试。
            return Array.Empty<JsonElement>();
        }
    }

    /// <summary>解析一个 JSON 数组文本，并把元素复制出文档生命周期。</summary>
    /// <param name="json">数组文本。</param>
    /// <returns>元素列表；不是数组或解析失败时为空。</returns>
    private static IReadOnlyList<JsonElement> ParseArray(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<JsonElement>();
            return document.RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<JsonElement>();
        }
    }

    /// <summary>
    /// 构造一条草稿：归一化 → 校验 → 去重。任何一步失败都只影响这一条。
    /// </summary>
    /// <param name="index">序号。</param>
    /// <param name="element">模型给出的 JSON 对象。</param>
    /// <param name="existing">已有待办。</param>
    /// <param name="seen">本批已出现过的去重键。</param>
    /// <param name="zone">时区。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>草稿。</returns>
    private static TodoDraft Build(
        int index,
        JsonElement element,
        IReadOnlyList<TodoItem> existing,
        HashSet<string> seen,
        TimeZoneInfo zone,
        DateTimeOffset now)
    {
        var warnings = new List<string>();
        var errors = new List<string>();

        var title = TodoTextNormalizer.Normalize(ReadString(element, "title")).Trim();
        if (title.Length == 0) errors.Add("缺少标题。");
        else if (title.Length > TodoItem.MaxTitleLength) errors.Add($"标题超过 {TodoItem.MaxTitleLength} 字。");

        var notes = TodoTextNormalizer.Normalize(ReadString(element, "notes")).Trim();
        if (notes.Length == 0) notes = string.Empty;
        if (notes.Length > TodoItem.MaxNotesLength) errors.Add($"备注超过 {TodoItem.MaxNotesLength} 字。");

        var (eventTimeText, endTimeText) = SplitRange(ReadString(element, "eventTime"), ReadString(element, "endTime"));
        var eventTimeParsed = TryParseTime(eventTimeText, out var eventTime);
        if (!eventTimeParsed) errors.Add($"开始时间「{eventTimeText}」不是 HH:mm 格式。");

        TimeOnly? endTime = null;
        if (endTimeText.Length > 0)
        {
            if (!TryParseTime(endTimeText, out var parsedEnd))
                errors.Add($"结束时间「{endTimeText}」不是 HH:mm 格式。");
            else if (eventTimeParsed && parsedEnd <= eventTime)
                errors.Add("结束时间必须晚于开始时间。");
            else
                endTime = parsedEnd;
        }

        // 回传给界面与 /batch 的一律是两位补零的 HH:mm：模型常给 `8:20`，
        // 而 /batch 的契约层用的是严格 `HH:mm` 解析，原样回传会让用户在确认后收到 400。
        var eventTimeOut = eventTimeParsed
            ? eventTime.ToString(TimeFormat, CultureInfo.InvariantCulture)
            : eventTimeText;
        var endTimeOut = endTime?.ToString(TimeFormat, CultureInfo.InvariantCulture);

        var weekdays = ReadWeekdays(element, out var weekdaysMalformed);
        if (weekdaysMalformed) errors.Add("星期取值必须在 1–7 之间。");

        var startDateText = ReadString(element, "startDate").Trim();
        DateOnly? startDate = null;
        if (startDateText.Length > 0)
        {
            if (TryParseDate(startDateText, out var parsedDate)) startDate = parsedDate;
            else errors.Add($"日期「{startDateText}」不是 yyyy-MM-dd 格式。");
        }

        var repeatMode = ResolveRepeatMode(ReadString(element, "repeatMode"), weekdays, startDate, warnings);
        if (!TodoRepeatModes.IsValid(repeatMode)) errors.Add($"重复方式「{repeatMode}」无效。");
        if (repeatMode == TodoRepeatModes.Weekly && weekdays.Count == 0)
            errors.Add("选择「自定义周几」时至少要指定一天。");
        if (repeatMode == TodoRepeatModes.None && startDate is null)
            errors.Add("不重复的待办需要指定日期。");

        var leadMinutes = ReadInt(element, "leadMinutes") ?? 10;
        if (leadMinutes < 0 || leadMinutes > TodoItem.MaxLeadMinutes)
            errors.Add($"提前量必须在 0–{TodoItem.MaxLeadMinutes} 分钟之间。");

        var priority = ReadInt(element, "priority") ?? 0;
        var muted = ReadBool(element, "muted");

        // 派生值只信计算器：模型的算术能力不可依赖，它只说"几点、怎么重复"。
        DateTimeOffset? occurrence = null;
        if (errors.Count == 0)
        {
            occurrence = TodoOccurrenceCalculator.NextOccurrence(
                repeatMode == TodoRepeatModes.None ? startDate : null,
                repeatMode,
                weekdays,
                eventTime,
                leadMinutes,
                zone,
                now);

            if (occurrence is null) errors.Add("按这个时间和重复方式算不出未来的提醒时刻。");
            else if (occurrence.Value - now > TimeSpan.FromDays(8))
                warnings.Add($"下一次提醒在 {Math.Round((occurrence.Value - now).TotalDays)} 天后。");
        }

        var status = errors.Count > 0 ? TodoDraftStatuses.Invalid : TodoDraftStatuses.Ok;
        Guid? duplicateOfId = null;

        // 只有本身合法的草稿才谈得上"重复"。
        if (status == TodoDraftStatuses.Ok)
        {
            var key = DuplicateKey(title, repeatMode, eventTime, weekdays, startDate);
            if (!seen.Add(key))
            {
                status = TodoDraftStatuses.Duplicate;
                warnings.Add("与本批次中更早的一条重复。");
            }
            else if (FindExisting(existing, title, repeatMode, eventTime, weekdays, startDate) is { } match)
            {
                status = TodoDraftStatuses.Duplicate;
                duplicateOfId = match;
                warnings.Add("已经有相同的待办。");
            }
        }

        return new TodoDraft(
            index,
            title,
            notes.Length == 0 ? null : notes,
            eventTimeOut,
            endTimeOut,
            leadMinutes,
            startDate is null ? null : startDate.Value.ToString(DateFormat, CultureInfo.InvariantCulture),
            repeatMode,
            weekdays,
            muted,
            priority,
            status,
            warnings,
            errors,
            duplicateOfId);
    }

    /// <summary>
    /// 决定重复方式：模型没给时按"有星期就自定义、有日期就一次性、两者都没有就每天"推断，
    /// 并把推断这件事本身告诉用户（静默猜测是最难排查的 bug 来源）。
    /// </summary>
    /// <param name="value">模型给出的值。</param>
    /// <param name="weekdays">解析出的星期集合。</param>
    /// <param name="startDate">解析出的日期。</param>
    /// <param name="warnings">警告收集器。</param>
    /// <returns>最终的重复模式。</returns>
    private static string ResolveRepeatMode(
        string value,
        IReadOnlyList<int> weekdays,
        DateOnly? startDate,
        List<string> warnings)
    {
        var normalized = TodoTextNormalizer.Normalize(value).Trim().ToLowerInvariant();
        if (TodoRepeatModes.IsValid(normalized)) return normalized;

        if (weekdays.Count > 0)
        {
            warnings.Add("未说明重复方式，已按「自定义周几」处理。");
            return TodoRepeatModes.Weekly;
        }

        if (startDate is not null)
        {
            warnings.Add("未说明重复方式，已按「不重复」处理。");
            return TodoRepeatModes.None;
        }

        warnings.Add("未说明日期与重复方式，已按「每天」处理，请确认。");
        return TodoRepeatModes.Daily;
    }

    /// <summary>重复检测键：同标题 + 同重复方式 + 同时刻 + 同星期 + 同日期。</summary>
    private static string DuplicateKey(
        string title,
        string repeatMode,
        TimeOnly eventTime,
        IReadOnlyList<int> weekdays,
        DateOnly? startDate) =>
        string.Join(
            '\u001f',
            title,
            repeatMode,
            eventTime.ToString(TimeFormat, CultureInfo.InvariantCulture),
            string.Join(',', weekdays.Order()),
            startDate?.ToString(DateFormat, CultureInfo.InvariantCulture) ?? "-");

    /// <summary>在已有待办里找相同的一条；跳过已关闭的（用户已经明确不要它了）。</summary>
    /// <param name="existing">已有待办。</param>
    /// <param name="title">标题。</param>
    /// <param name="repeatMode">重复方式。</param>
    /// <param name="eventTime">时刻。</param>
    /// <param name="weekdays">星期集合。</param>
    /// <param name="startDate">日期。</param>
    /// <returns>命中时返回其 ID。</returns>
    private static Guid? FindExisting(
        IReadOnlyList<TodoItem> existing,
        string title,
        string repeatMode,
        TimeOnly eventTime,
        IReadOnlyList<int> weekdays,
        DateOnly? startDate)
    {
        var key = DuplicateKey(title, repeatMode, eventTime, weekdays, startDate);
        foreach (var item in existing)
        {
            if (!item.Enabled) continue;
            if (DuplicateKey(item.Title, item.RepeatMode, item.EventTime, item.Weekdays, item.StartDate) == key)
                return item.Id;
        }

        return null;
    }

    /// <summary>
    /// 把「一个字段塞了两段时间」拆成开始与结束。
    ///
    /// <para>
    /// 设计里那个例子 <c>8:20-9:20 上英语课</c> 就是最容易出现这种错误的输入：
    /// 模型很可能把 <c>"08:20-09:20"</c> 整个塞进 <c>eventTime</c>，而 <c>endTime</c> 留空。
    /// 不拆的话这条会变成"开始时间格式非法"，用户看到的是一个莫名其妙的报错。
    /// </para>
    /// </summary>
    /// <param name="eventRaw">模型给的开始时间字段。</param>
    /// <param name="endRaw">模型给的结束时间字段。</param>
    /// <returns>归一化后的（开始, 结束）文本对。</returns>
    private static (string EventTime, string EndTime) SplitRange(string eventRaw, string endRaw)
    {
        var eventText = TodoTextNormalizer.Normalize(eventRaw).Trim();
        var endText = TodoTextNormalizer.Normalize(endRaw).Trim();

        // 只有"开始字段里有连字符、且结束字段是空的"才拆：结束字段有值时尊重模型。
        if (endText.Length == 0 && eventText.Contains('-'))
        {
            var parts = eventText.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && TryParseTime(parts[0], out _) && TryParseTime(parts[1], out _))
                return (parts[0], parts[1]);
        }

        return (eventText, endText);
    }

    /// <summary>解析 <c>HH:mm</c>；也接受 <c>H:mm</c>（模型常省略前导零）。</summary>
    /// <param name="value">时刻文本。</param>
    /// <param name="result">解析结果。</param>
    /// <returns>成功时为 true。</returns>
    private static bool TryParseTime(string value, out TimeOnly result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        foreach (var format in new[] { TimeFormat, "H:mm", "HH:mm:ss", "H:mm:ss" })
        {
            if (TimeOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
                return true;
        }

        return false;
    }

    /// <summary>解析 <c>yyyy-MM-dd</c>；也接受 <c>yyyy/M/d</c> 与 <c>yyyy-M-d</c>。</summary>
    /// <param name="value">日期文本。</param>
    /// <param name="result">解析结果。</param>
    /// <returns>成功时为 true。</returns>
    private static bool TryParseDate(string value, out DateOnly result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        foreach (var format in new[] { DateFormat, "yyyy/M/d", "yyyy-M-d", "yyyy.MM.dd" })
        {
            if (DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
                return true;
        }

        return false;
    }

    /// <summary>读取星期集合。也接受 <c>"1,3,5"</c> 字符串与星期中文名。</summary>
    /// <param name="element">JSON 对象。</param>
    /// <param name="malformed">是否出现了越界或无法识别的值。</param>
    /// <returns>升序去重后的合法星期集合。</returns>
    private static IReadOnlyList<int> ReadWeekdays(JsonElement element, out bool malformed)
    {
        malformed = false;
        var days = new List<int>();

        if (!element.TryGetProperty("weekdays", out var value) || value.ValueKind == JsonValueKind.Null)
            return Array.Empty<int>();

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
            {
                switch (entry.ValueKind)
                {
                    case JsonValueKind.Number when entry.TryGetInt32(out var number):
                        if (number is >= TodoItem.MinIsoWeekday and <= TodoItem.MaxIsoWeekday) days.Add(number);
                        else malformed = true;
                        break;
                    case JsonValueKind.String:
                        if (!TryParseWeekday(entry.GetString(), days)) malformed = true;
                        break;
                    default:
                        malformed = true;
                        break;
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            foreach (var part in value.GetString()!.Split([',', '、', ' ', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryParseWeekday(part, days)) malformed = true;
            }
        }
        else
        {
            malformed = true;
        }

        return days.Distinct().Order().ToArray();
    }

    /// <summary>把单个星期表示解析成 ISO 星期（周一=1）。支持数字与中文。</summary>
    /// <param name="value">原始文本。</param>
    /// <param name="days">收集器。</param>
    /// <returns>识别成功时为 true。</returns>
    private static bool TryParseWeekday(string? value, List<int> days)
    {
        var text = TodoTextNormalizer.Normalize(value).Trim();
        if (text.Length == 0) return false;

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            if (number is >= TodoItem.MinIsoWeekday and <= TodoItem.MaxIsoWeekday)
            {
                days.Add(number);
                return true;
            }

            return false;
        }

        var iso = text switch
        {
            "周一" or "星期一" or "礼拜一" or "一" => 1,
            "周二" or "星期二" or "礼拜二" or "二" => 2,
            "周三" or "星期三" or "礼拜三" or "三" => 3,
            "周四" or "星期四" or "礼拜四" or "四" => 4,
            "周五" or "星期五" or "礼拜五" or "五" => 5,
            "周六" or "星期六" or "礼拜六" or "六" => 6,
            "周日" or "周天" or "星期日" or "星期天" or "礼拜日" or "日" or "天" => 7,
            _ => 0
        };

        if (iso == 0) return false;
        days.Add(iso);
        return true;
    }

    /// <summary>读取字符串字段；缺失或类型不符返回空串。</summary>
    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>读取整数字段；也接受数字字符串。</summary>
    private static int? ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    /// <summary>读取布尔字段；也接受 <c>"true"/"1"</c> 这类字符串。</summary>
    private static bool ReadBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return false;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => value.GetString() is "1" or "true" or "True",
            _ => false
        };
    }
}
