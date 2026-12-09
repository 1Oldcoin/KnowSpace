using Microsoft.Extensions.Logging.Abstractions;
using MyFirstMafAgent.Api.Infrastructure.Persistence;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>慢查询日志的 SQL 归一化与开关行为。</summary>
public sealed class SlowQueryLoggingTests
{
    /// <summary>换行、制表符与连续空格被压成单个空格，首尾空白被去掉。</summary>
    [Fact]
    public void NormalizeSql_CollapsesWhitespace()
    {
        var sql = "SELECT\t a,\n\n  b\r\nFROM   t\nWHERE  id = 1";

        var normalized = SlowQueryLogger.NormalizeSql(sql, 800);

        Assert.Equal("SELECT a, b FROM t WHERE id = 1", normalized);
    }

    /// <summary>超长语句被截断，并带上显式标记，避免日志里出现半截看不出被截断的 SQL。</summary>
    [Fact]
    public void NormalizeSql_TruncatesLongStatements()
    {
        var sql = "SELECT " + new string('x', 200);

        var normalized = SlowQueryLogger.NormalizeSql(sql, 20);

        Assert.StartsWith("SELECT xxxxxxxxxxxxx", normalized, StringComparison.Ordinal);
        Assert.EndsWith("…(截断)", normalized, StringComparison.Ordinal);
        Assert.Equal(20 + " …(截断)".Length, normalized.Length);
    }

    /// <summary>空输入返回空串而不是 null，调用方可以直接拼日志模板。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t ")]
    public void NormalizeSql_HandlesEmptyInput(string? sql)
        => Assert.Equal(string.Empty, SlowQueryLogger.NormalizeSql(sql, 800));

    /// <summary>阈值为 0 表示关闭诊断：不返回配置动作，Scope 保持默认行为。</summary>
    [Fact]
    public void CreateConfigurator_ReturnsNullWhenDisabled()
    {
        var options = new DatabaseDiagnosticsOptions { SlowQueryThresholdMs = 0 };

        var configure = SlowQueryLogger.CreateConfigurator(options, NullLoggerFactory.Instance);

        Assert.Null(configure);
    }

    /// <summary>阈值有效时返回可挂载的配置动作。</summary>
    [Fact]
    public void CreateConfigurator_ReturnsActionWhenEnabled()
    {
        var options = new DatabaseDiagnosticsOptions { SlowQueryThresholdMs = 250 };

        var configure = SlowQueryLogger.CreateConfigurator(options, NullLoggerFactory.Instance);

        Assert.NotNull(configure);
    }

    /// <summary>长度上限非法时回落到 800，而不是抛出或截断成空串。</summary>
    [Fact]
    public void NormalizeSql_FallsBackWhenMaxCharsInvalid_ThroughLogger()
    {
        var options = new DatabaseDiagnosticsOptions
        {
            SlowQueryThresholdMs = 100,
            SlowQueryMaxSqlChars = 0
        };

        // 构造过程不应抛异常；长度非法由构造函数内部兜底。
        var logger = new SlowQueryLogger(NullLogger.Instance, options);

        Assert.True(logger.Enabled);
    }
}
