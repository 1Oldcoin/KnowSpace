using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyFirstMafAgent.Api.Domain.Knowledge;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// <c>learning_profiles</c> 的映射实体。
///
/// <para>
/// 画像主体存成 JSON 文本（<see cref="Payload"/>）而不是拆成十几张宽表：
/// 画像字段还会随 N4 演进，而拆列会让每次改结构都要动 DDL 与升级脚本。
/// 需要检索的只有「哪个知识库、哪一天」两列，它们保持独立。
/// </para>
/// </summary>
[SugarTable("learning_profiles")]
[SugarIndex(
    "ux_learning_profiles_base_date",
    nameof(KnowledgeBaseId), OrderByType.Asc,
    nameof(ProfileDate), OrderByType.Asc,
    true)]
public sealed class LearningProfileSchemaEntity
{
    /// <summary>主键。</summary>
    [SugarColumn(ColumnName = "id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid Id { get; set; }

    /// <summary>所属知识库。</summary>
    [SugarColumn(ColumnName = "knowledge_base_id", ColumnDataType = "uuid", IsNullable = false)]
    public Guid KnowledgeBaseId { get; set; }

    /// <summary>
    /// 画像所属的本地日期。
    /// <para>
    /// 存 <c>text</c>（<c>yyyy-MM-dd</c>）而不是 <c>date</c>：本项目在 Npgsql 的
    /// <c>date</c> 映射上已经栽过，写读两侧一律走字符串，比较用等值或字符串排序即可。
    /// </para>
    /// </summary>
    [SugarColumn(ColumnName = "profile_date", ColumnDataType = "text", IsNullable = false)]
    public string ProfileDate { get; set; } = string.Empty;

    /// <summary>生成时刻（UTC）。</summary>
    [SugarColumn(ColumnName = "generated_at", ColumnDataType = "timestamptz", IsNullable = false)]
    public DateTimeOffset GeneratedAt { get; set; }

    /// <summary>统计窗口天数，便于审计"这份画像是几天的口径"。</summary>
    [SugarColumn(ColumnName = "window_days", ColumnDataType = "int4", IsNullable = false)]
    public int WindowDays { get; set; }

    /// <summary>画像 JSON。</summary>
    [SugarColumn(ColumnName = "payload", ColumnDataType = "text", IsNullable = false)]
    public string Payload { get; set; } = string.Empty;
}

/// <summary>
/// 学习画像仓储（SqlSugar 实现）。
///
/// <para>
/// 只做「按日期覆盖写入 + 读最新 + 读最近若干份」，不做增量更新：
/// 画像是某一天那一刻的快照，事后修改历史快照会让趋势变成假的。
/// </para>
/// </summary>
public sealed class SqlSugarLearningProfileStore(
    SqlSugarScope database,
    ILogger<SqlSugarLearningProfileStore>? logger = null) : ILearningProfileStore
{
    /// <summary>日期列格式：ISO 8601 日期部分。与待办仓储保持一致。</summary>
    internal const string DateFormat = "yyyy-MM-dd";

    /// <summary>
    /// 清理过期快照的 SQL。列是 <c>text</c> 且格式固定，字典序即日期序。
    /// 参数化：阈值来自代码而不是用户输入，但仍不拼字符串（拼串是坏习惯的入口）。
    /// </summary>
    private const string DeleteBeforeSql = "DELETE FROM learning_profiles WHERE profile_date < @threshold";

    /// <summary>JSON 序列化选项：camelCase，与 API 响应保持一致。</summary>
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>建表。结构检查由 <c>SchemaStamp</c> 决定是否跳过。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="ensureSchema">是否执行 DDL；false 表示结构指纹一致，直接跳过。</param>
    public Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true)
    {
        if (!ensureSchema) return Task.CompletedTask;

        database.CodeFirst.InitTables<LearningProfileSchemaEntity>();
        logger?.LogInformation("Learning profile schema ready");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 写入（或覆盖同日）快照。
    ///
    /// <para>
    /// 用「先删同日、再插入」而不是 upsert：同日只有一份快照时，
    /// upsert 需要手写 <c>ON CONFLICT</c> SQL，而本项目约定业务写入走 SqlSugar 表达式。
    /// 删除+插入在同一个事务里，结果等价，且不依赖主键由谁生成。
    /// </para>
    /// </summary>
    /// <param name="profile">画像。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SaveAsync(LearningProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var date = profile.ProfileDate.ToString(DateFormat, CultureInfo.InvariantCulture);
        var entity = new LearningProfileSchemaEntity
        {
            Id = Guid.NewGuid(),
            KnowledgeBaseId = profile.KnowledgeBaseId,
            ProfileDate = date,
            // timestamptz 必须写 UTC，否则 Npgsql 会因为“带偏移量的本地时间”而报错或存错。
            GeneratedAt = profile.GeneratedAt.ToUniversalTime(),
            WindowDays = profile.WindowDays,
            Payload = JsonSerializer.Serialize(profile, SerializerOptions),
        };

        await database.UseTransactionAsync(async () =>
        {
            await database.Deleteable<LearningProfileSchemaEntity>()
                .Where(row => row.KnowledgeBaseId == profile.KnowledgeBaseId && row.ProfileDate == date)
                .ExecuteCommandAsync(cancellationToken);

            await database.Insertable(entity).ExecuteCommandAsync(cancellationToken);
            return true;
        });
    }

    /// <summary>读取最新的快照；没有则返回 null。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<LearningProfile?> GetLatestAsync(Guid knowledgeBaseId, CancellationToken cancellationToken)
    {
        var row = await database.Queryable<LearningProfileSchemaEntity>()
            .Where(item => item.KnowledgeBaseId == knowledgeBaseId)
            .OrderBy(item => item.ProfileDate, OrderByType.Desc)
            .FirstAsync(cancellationToken);

        return row is null ? null : Deserialize(row, logger);
    }

    /// <summary>读取最近的若干快照（日期倒序）。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="limit">最多返回条数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<IReadOnlyList<LearningProfile>> ListRecentAsync(
        Guid knowledgeBaseId,
        int limit,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit, 1, LearningProfileLimits.MaxSnapshots);
        var rows = await database.Queryable<LearningProfileSchemaEntity>()
            .Where(item => item.KnowledgeBaseId == knowledgeBaseId)
            .OrderBy(item => item.ProfileDate, OrderByType.Desc)
            .Take(take)
            .ToListAsync(cancellationToken);

        var profiles = new List<LearningProfile>(rows.Count);
        foreach (var row in rows)
        {
            var profile = Deserialize(row, logger);
            if (profile is not null) profiles.Add(profile);
        }

        return profiles;
    }

    /// <summary>清理早于指定日期的快照；返回删除条数。</summary>
    /// <param name="before">保留该日期及之后的快照。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<int> DeleteBeforeAsync(DateOnly before, CancellationToken cancellationToken)
    {
        // 日期列是 text 且格式固定（yyyy-MM-dd），字符串比较等价于日期比较（长度一致、零填充）。
        //
        // 这里必须用参数化 SQL 而不是 `Where(row => string.Compare(row.ProfileDate, x) < 0)`：
        // SqlSugar 的表达式翻译不支持 string.Compare，会在运行时抛
        // "当前表达式 Compare(...) 不支持"——而且是要等到夜间任务跑到最后一步才炸，
        // 前面辛苦重建的快照全都白做。
        var threshold = before.ToString(DateFormat, CultureInfo.InvariantCulture);
        return await database.Ado.ExecuteCommandAsync(
            DeleteBeforeSql,
            new List<SugarParameter> { new("@threshold", threshold) });
    }

    /// <summary>反序列化一行；损坏的 JSON 只记日志并跳过，不让一条坏数据毁掉整份列表。</summary>
    /// <param name="row">数据库行。</param>
    /// <param name="log">日志。</param>
    /// <returns>画像；无法解析时返回 null。</returns>
    private static LearningProfile? Deserialize(LearningProfileSchemaEntity row, ILogger? log)
    {
        try
        {
            return JsonSerializer.Deserialize<LearningProfile>(row.Payload, SerializerOptions);
        }
        catch (JsonException exception)
        {
            log?.LogWarning(
                exception,
                "Learning profile payload for knowledge base {KnowledgeBaseId} on {ProfileDate} is unreadable",
                row.KnowledgeBaseId,
                row.ProfileDate);
            return null;
        }
    }
}
