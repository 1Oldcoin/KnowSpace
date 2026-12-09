namespace MyFirstMafAgent.Api.Domain.Todos;

/// <summary>
/// 文本归一：把中文输入里常见的全角字符换成半角，供时间/日期解析使用。
///
/// <para>
/// 为什么必须做：用户和模型都会写出 <c>８：２０</c>（全角数字 + 全角冒号）、
/// <c>08：20</c>（半角数字 + 全角冒号）、<c>8-20</c>（用减号代替冒号）。
/// 只靠正则或只靠模型都会漏一半——两边都"看起来没问题"，到解析时才炸。
/// 先把输入摊平成半角，后面就只有一种形状要处理。
/// </para>
///
/// <para>
/// 刻意<b>不</b>动正文里的中文标点（引号、顿号在标题里是正常写法），
/// 只映射会与时间/日期/分隔符混淆的那几个。
/// </para>
/// </summary>
public static class TodoTextNormalizer
{
    /// <summary>
    /// 归一化一个字符串。没有需要替换的字符时返回原实例（避免每次都为干净输入分配新串）。
    /// </summary>
    /// <param name="value">原始文本。</param>
    /// <returns>半角化后的文本；输入为 null 时返回空串。</returns>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var firstNeedingChange = -1;
        for (var index = 0; index < value.Length; index++)
        {
            if (Map(value[index]) != value[index])
            {
                firstNeedingChange = index;
                break;
            }
        }

        if (firstNeedingChange < 0) return value;

        var buffer = new char[value.Length];
        value.CopyTo(0, buffer, 0, value.Length);
        for (var index = firstNeedingChange; index < buffer.Length; index++)
            buffer[index] = Map(buffer[index]);

        return new string(buffer);
    }

    /// <summary>
    /// 单个字符的半角映射。只有明确列出的字符会被替换，其余原样返回。
    /// </summary>
    /// <param name="value">待映射的字符。</param>
    /// <returns>映射后的字符。</returns>
    private static char Map(char value) => value switch
    {
        // 全角 ASCII（！ 到 ～）：整体平移 0xFEE0 就是对应半角字符，
        // 数字、冒号、减号、句点、逗号、括号全覆盖。
        >= '\uFF01' and <= '\uFF5E' => (char)(value - 0xFEE0),
        // 表意空格：粘贴课程表最常见的坑，肉眼与普通空格无法区分。
        '\u3000' => ' ',
        // 中文句号 / 顿号：在时间与日期分隔位上是"半角点/逗号"的意思。
        '\u3002' => '.',
        '\u3001' => ',',
        // 各种连字符与波浪号：8-20、8–20、8—20、8〜20 都应视为同一个分隔符。
        '\u301C' => '~',
        '\u2013' => '-',
        '\u2014' => '-',
        '\u2212' => '-',
        _ => value
    };
}
