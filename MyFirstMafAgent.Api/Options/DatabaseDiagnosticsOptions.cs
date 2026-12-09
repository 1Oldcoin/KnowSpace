namespace MyFirstMafAgent.Api.Options;

/// <summary>数据库诊断开关。当前只覆盖慢查询日志，默认值保证「不配置也有用」。</summary>
public sealed class DatabaseDiagnosticsOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// 慢查询阈值（毫秒）。执行时间大于等于该值的语句会打一条 Warning，
    /// 内容为耗时 + 归一化后的 SQL 文本，<b>不包含参数值</b>。
    /// 设为 0 或负数关闭该日志。
    /// </summary>
    public int SlowQueryThresholdMs { get; set; } = 500;

    /// <summary>日志里 SQL 文本的最大长度；超长语句会被截断（前缀保留，便于定位）。</summary>
    public int SlowQueryMaxSqlChars { get; set; } = 800;
}
