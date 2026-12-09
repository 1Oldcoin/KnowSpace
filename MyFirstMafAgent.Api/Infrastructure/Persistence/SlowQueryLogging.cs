using System.Text;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Options;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 慢查询日志：通过 SqlSugar AOP 记录执行时间超过阈值的语句。
///
/// <para>
/// 为什么需要它：项目里大量查询是手写 SqlSugar 表达式或拼接的 SQL，慢在哪里只能靠人肉猜。
/// 这里只输出「耗时 + 归一化 SQL」，<b>绝不输出参数值</b>——业务参数里可能有知识库正文、
/// 聊天内容和个人资料，写进日志等于把私人数据落盘。
/// </para>
///
/// <para>
/// 因此诊断能力有意做成「条件编译级别」：默认阈值 500 ms，正常请求基本不会触发；
/// 需要在现场定位问题时把 <c>Database:SlowQueryThresholdMs</c> 调小即可，无需改代码。
/// </para>
/// </summary>
internal sealed class SlowQueryLogger
{
    /// <summary>AOP 回调里同一线程可能重入（子查询），用 AsyncLocal 记录最内层的起点。</summary>
    private readonly AsyncLocal<long?> pendingStart = new();

    private readonly ILogger logger;
    private readonly int thresholdMs;
    private readonly int maxSqlChars;

    /// <summary>用选项创建实例；阈值或长度非法时回落到安全默认值（阈值非法同时意味着关闭）。</summary>
    /// <param name="logger">目标日志器。</param>
    /// <param name="options">诊断选项。</param>
    public SlowQueryLogger(ILogger logger, DatabaseDiagnosticsOptions options)
    {
        this.logger = logger;
        Enabled = options.SlowQueryThresholdMs > 0;
        thresholdMs = Enabled ? options.SlowQueryThresholdMs : int.MaxValue;
        maxSqlChars = options.SlowQueryMaxSqlChars > 0 ? options.SlowQueryMaxSqlChars : 800;
    }

    /// <summary>是否启用；阈值为 0 或负数时为 false。</summary>
    public bool Enabled { get; }

    /// <summary>
    /// 把慢查询回调挂到一个 SqlSugar 客户端上。
    /// <para>
    /// 必须对**每个**客户端调用：<see cref="SqlSugarScope"/> 会在每个作用域创建独立客户端，
    /// 只在 Scope 上设置一次在并发场景下会漏掉上下文。
    /// </para>
    /// </summary>
    /// <param name="client">要挂载的客户端。</param>
    public void AttachTo(SqlSugarClient client)
    {
        if (!Enabled) return;

        client.Aop.OnLogExecuting = (_, _) => pendingStart.Value = Environment.TickCount64;

        client.Aop.OnLogExecuted = (sql, _) =>
        {
            // 参数数组刻意不使用：见类型注释里的数据保护要求。
            var startedAt = pendingStart.Value;
            pendingStart.Value = null;

            var elapsedMs = startedAt is null
                ? client.Ado.SqlExecutionTime.TotalMilliseconds
                : Environment.TickCount64 - startedAt.Value;

            if (elapsedMs < thresholdMs) return;

            logger.LogWarning(
                "慢查询 {ElapsedMilliseconds} ms（阈值 {ThresholdMs} ms）：{Sql}",
                Math.Round(elapsedMs, 1),
                thresholdMs,
                NormalizeSql(sql, maxSqlChars));
        };
    }

    /// <summary>
    /// 把 SQL 压成单行并截断，避免一条 Warning 里塞进几十行格式化语句。
    /// </summary>
    /// <param name="sql">原始 SQL 文本。</param>
    /// <param name="maxChars">最大保留长度。</param>
    internal static string NormalizeSql(string? sql, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(sql)) return string.Empty;

        var builder = new StringBuilder(sql.Length);
        var lastWasSpace = false;
        foreach (var ch in sql)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (lastWasSpace) continue;
                lastWasSpace = true;
                builder.Append(' ');
                continue;
            }

            lastWasSpace = false;
            builder.Append(ch);
        }

        var normalized = builder.ToString().Trim();
        if (normalized.Length <= maxChars) return normalized;

        return string.Concat(normalized.AsSpan(0, maxChars), " …(截断)");
    }

    /// <summary>
    /// 由选项创建并挂载到 SqlSugarScope 的工厂：Scope 每次新建上下文时都会回调 <paramref name="configure"/>。
    /// </summary>
    /// <param name="options">诊断选项。</param>
    /// <param name="loggerFactory">日志工厂。</param>
    public static Action<SqlSugarClient>? CreateConfigurator(
        DatabaseDiagnosticsOptions options, ILoggerFactory loggerFactory)
    {
        if (options.SlowQueryThresholdMs <= 0) return null;

        var slowQueries = new SlowQueryLogger(
            loggerFactory.CreateLogger("MyFirstMafAgent.Api.Sql"), options);
        return slowQueries.AttachTo;
    }
}
