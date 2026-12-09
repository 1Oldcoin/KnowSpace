namespace MyFirstMafAgent.Api.Domain.Todos;

/// <summary>
/// 重复模式取值。
///
/// <para>
/// 只有三档，对应界面上的三档单选：不重复 / 每天 / 自定义周几。
/// 刻意<b>不</b>提供「每天 + 跳过工作日」这种正交开关——那会产生
/// 「不重复 + 跳过工作日」这种无意义组合，只能靠两处校验去堵。
/// </para>
/// </summary>
public static class TodoRepeatModes
{
    /// <summary>不重复：只在 <c>start_date</c> 那天提醒一次。</summary>
    public const string None = "none";

    /// <summary>每天：忽略 <c>weekdays</c>。</summary>
    public const string Daily = "daily";

    /// <summary>自定义周几：由 <c>weekdays</c> 决定（ISO 星期，周一=1）。</summary>
    public const string Weekly = "weekly";

    /// <summary>判断取值是否合法。</summary>
    /// <param name="value">待检查的取值。</param>
    /// <returns>是三者之一时为 true。</returns>
    public static bool IsValid(string? value) => value is None or Daily or Weekly;

    /// <summary>判断是否为循环模式（<c>daily</c> / <c>weekly</c>）。</summary>
    /// <param name="value">待检查的取值。</param>
    /// <returns>循环时为 true。</returns>
    public static bool IsRepeating(string? value) => value is Daily or Weekly;
}

/// <summary>待办来源：手工新建还是 AI 解析产出。仅用于展示与回溯。</summary>
public static class TodoSources
{
    /// <summary>用户手工新建。</summary>
    public const string Manual = "Manual";

    /// <summary>由 AI 解析生成（经用户确认后落库）。</summary>
    public const string Ai = "Ai";

    /// <summary>判断取值是否合法。</summary>
    /// <param name="value">待检查的取值。</param>
    /// <returns>是二者之一时为 true。</returns>
    public static bool IsValid(string? value) => value is Manual or Ai;
}

/// <summary>
/// 待办不满足业务约束时抛出。端点层映射为 400（见 <c>ApiResults</c>）。
/// 与 <see cref="ArgumentNullException"/> 区分开：这是用户输入问题，不是编程错误。
/// </summary>
/// <param name="message">面向用户的中文说明。</param>
public sealed class TodoValidationException(string message) : Exception(message);
