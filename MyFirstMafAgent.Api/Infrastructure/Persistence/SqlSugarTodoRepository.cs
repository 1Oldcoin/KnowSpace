using System.Globalization;
using MyFirstMafAgent.Api.Domain.Todos;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 待办表结构。
///
/// <para>
/// <b>为什么日期与时刻用 <c>text</c> 而不是 <c>date</c> / <c>time</c></b>：
/// 仓库已经为这两个类型付过两次代价（见 <c>DateColumnBindingTests</c> 与
/// <c>SqlSugarStudyRepository</c> 的注释）——SqlSugar 5.1.4.221 会按 CLR 类型把参数定成
/// <c>DbType.DateTime</c>，Npgsql 9 把它映射到 <c>timestamptz</c>，插入 <c>date</c> 列时直接抛
/// 「Cannot write DateTime with Kind=Unspecified…」；改成 <c>DateOnly</c> 后还会额外塞一个
/// SQL 里根本没引用的 <c>@xxx_ts0</c> 参数，照炸。
/// </para>
///
/// <para>
/// 这两列<b>不参与任何 WHERE / ORDER BY</b>：调度只看 <c>next_remind_at</c>（timestamptz，
/// <see cref="DateTimeOffset"/> 在仓库里到处都在用且已验证可用）。因此用 <c>text</c> 存
/// <c>yyyy-MM-dd</c> / <c>HH:mm</c> 既避开踩过的坑，也不损失任何能力。
/// </para>
/// </summary>
[SugarTable("todos")]
[SugarIndex("ix_todos_next_remind", nameof(NextRemindAt), OrderByType.Asc, false)]
public sealed class TodoSchemaEntity
{
    [SugarColumn(ColumnName = "id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid Id { get; set; }

    [SugarColumn(ColumnName = "title", ColumnDataType = "text", IsNullable = false)]
    public string Title { get; set; } = string.Empty;

    [SugarColumn(ColumnName = "notes", ColumnDataType = "text", IsNullable = true)]
    public string? Notes { get; set; }

    /// <summary>事项墙钟时刻，<c>HH:mm</c>。</summary>
    [SugarColumn(ColumnName = "event_time", ColumnDataType = "text", IsNullable = false)]
    public string EventTime { get; set; } = "00:00";

    /// <summary>可选的结束时刻，<c>HH:mm</c>；仅展示。</summary>
    [SugarColumn(ColumnName = "end_time", ColumnDataType = "text", IsNullable = true)]
    public string? EndTime { get; set; }

    [SugarColumn(ColumnName = "lead_minutes", ColumnDataType = "integer", IsNullable = false, DefaultValue = "10")]
    public int LeadMinutes { get; set; }

    /// <summary>一次性待办的日期，<c>yyyy-MM-dd</c>；循环待办为 null。</summary>
    [SugarColumn(ColumnName = "start_date", ColumnDataType = "text", IsNullable = true)]
    public string? StartDate { get; set; }

    [SugarColumn(ColumnName = "repeat_mode", ColumnDataType = "text", IsNullable = false, DefaultValue = "'none'")]
    public string RepeatMode { get; set; } = TodoRepeatModes.None;

    /// <summary>ISO 星期集合，逗号分隔（如 <c>1,2,3,4,5</c>）；仅 <c>weekly</c> 有值。</summary>
    [SugarColumn(ColumnName = "weekdays", ColumnDataType = "text", IsNullable = true)]
    public string? Weekdays { get; set; }

    [SugarColumn(ColumnName = "next_remind_at", ColumnDataType = "timestamptz", IsNullable = true)]
    public DateTimeOffset? NextRemindAt { get; set; }

    [SugarColumn(ColumnName = "last_fired_at", ColumnDataType = "timestamptz", IsNullable = true)]
    public DateTimeOffset? LastFiredAt { get; set; }

    [SugarColumn(ColumnName = "last_completed_at", ColumnDataType = "timestamptz", IsNullable = true)]
    public DateTimeOffset? LastCompletedAt { get; set; }

    [SugarColumn(ColumnName = "enabled", ColumnDataType = "boolean", IsNullable = false, DefaultValue = "true")]
    public bool Enabled { get; set; }

    [SugarColumn(ColumnName = "muted", ColumnDataType = "boolean", IsNullable = false, DefaultValue = "false")]
    public bool Muted { get; set; }

    [SugarColumn(ColumnName = "priority", ColumnDataType = "integer", IsNullable = false, DefaultValue = "0")]
    public int Priority { get; set; }

    [SugarColumn(ColumnName = "source", ColumnDataType = "text", IsNullable = false, DefaultValue = "'Manual'")]
    public string Source { get; set; } = TodoSources.Manual;

    [SugarColumn(ColumnName = "created_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset CreatedAt { get; set; }

    [SugarColumn(ColumnName = "updated_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 批次幂等表：AI 草稿批量创建时，客户端生成一个批次号，服务端用它去重。
///
/// <para>
/// 单独一张表而不是给 <c>todos</c> 加列：一个批次对多行，加列会退化成"批次号重复出现在每行上"，
/// 既占空间又没法表达"这批已经处理完了"这一事实。
/// </para>
///
/// <para>
/// 主键就是批次号，故意不用自增/序列——幂等靠的就是主键冲突。
/// </para>
/// </summary>
[SugarTable("todo_batches")]
public sealed class TodoBatchSchemaEntity
{
    [SugarColumn(ColumnName = "client_batch_id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid ClientBatchId { get; set; }

    [SugarColumn(ColumnName = "created_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>本批创建的待办 ID，逗号分隔。空串表示"已抢占但还没写完"。</summary>
    [SugarColumn(ColumnName = "result_ids", ColumnDataType = "text", IsNullable = false, DefaultValue = "''")]
    public string ResultIds { get; set; } = string.Empty;
}

/// <summary>
/// 待办仓储（SqlSugar 实现）。
///
/// <para>
/// 所有「date/time → text」的转换都在这里成对出现，且都是 <c>internal static</c>：
/// 转换是纯函数，用单测钉住比让它在真库里出错便宜得多。
/// </para>
/// </summary>
public sealed class SqlSugarTodoRepository(SqlSugarScope database, ILogger<SqlSugarTodoRepository>? logger = null)
    : ITodoRepository
{
    /// <summary>时刻列格式：24 小时制两位补零。</summary>
    internal const string TimeFormat = "HH:mm";

    /// <summary>日期列格式：ISO 8601 日期部分。</summary>
    internal const string DateFormat = "yyyy-MM-dd";

    /// <summary>建表。结构检查由 <c>SchemaStamp</c> 决定是否跳过。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="ensureSchema">是否执行 DDL；false 表示结构指纹一致，直接跳过。</param>
    public Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true)
    {
        if (!ensureSchema) return Task.CompletedTask;

        database.CodeFirst.InitTables<TodoSchemaEntity>();
        database.CodeFirst.InitTables<TodoBatchSchemaEntity>();
        logger?.LogInformation("Todo schema ready");
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<TodoItem>> ListAsync(TodoQuery query, CancellationToken cancellationToken)
    {
        var rows = database.Queryable<TodoSchemaEntity>();

        if (!query.IncludeDisabled)
            rows = rows.Where(item => item.Enabled);

        // 提醒时刻可能为空（历史数据或已穷尽的一次性待办）：排到最后，不要因此让整行消失。
        var result = await rows
            .OrderBy(item => item.NextRemindAt, OrderByType.Asc)
            .OrderBy(item => item.Priority, OrderByType.Asc)
            .OrderBy(item => item.CreatedAt, OrderByType.Desc)
            .ToListAsync(cancellationToken);

        return result.Select(ToDomain).ToList();
    }

    public async Task<TodoItem?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await database.Queryable<TodoSchemaEntity>()
            .Where(item => item.Id == id)
            .FirstAsync(cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddAsync(TodoItem item, CancellationToken cancellationToken) =>
        await database.Insertable(ToEntity(item)).ExecuteCommandAsync(cancellationToken);

    /// <summary>
    /// 批量新增，并以批次号做幂等去重。
    ///
    /// <para>
    /// 顺序是刻意的：<b>先抢批次号，再插行</b>。抢不到就说明这一批之前已经写过了
    /// （或者正被另一个请求写着），此时如果先插行再判断，重放会插出两份重复待办。
    /// </para>
    ///
    /// <para>
    /// <c>ON CONFLICT DO NOTHING</c> 在并发下会<b>阻塞</b>到对方事务结束：
    /// 对方提交 → 本次影响 0 行 → 随后读回对方写好的 ID 列表；
    /// 对方回滚 → 本次插入成功 → 正常走创建分支。两种结局都不需要应用层加锁。
    /// </para>
    ///
    /// <para>
    /// 这里的 <c>created_at</c> 由 SQL 的 <c>now()</c> 填，不用 CLR 值：
    /// 幂等表的唯一职责是"这个号用过了"，时间只要正确即可，不必与业务的时钟对齐。
    /// </para>
    /// </summary>
    /// <param name="clientBatchId">客户端批次号。</param>
    /// <param name="items">要写入的待办。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>批次写入结果。</returns>
    public async Task<TodoBatchAddResult> AddBatchAsync(
        Guid clientBatchId,
        IReadOnlyList<TodoItem> items,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) return new TodoBatchAddResult(false, Array.Empty<Guid>());

        return await database.UseTransactionAsync(async () =>
        {
            var claim = await database.Ado.ExecuteCommandAsync(
                ClaimBatchSql,
                new List<SugarParameter> { new("@batchId", clientBatchId) });

            if (claim == 0)
            {
                var existing = await database.Queryable<TodoBatchSchemaEntity>()
                    .Where(row => row.ClientBatchId == clientBatchId)
                    .FirstAsync(cancellationToken);

                var claimed = ParseIds(existing?.ResultIds);
                logger?.LogInformation(
                    "Todo batch {BatchId} replayed with {Count} existing rows",
                    clientBatchId,
                    claimed.Count);
                return new TodoBatchAddResult(false, claimed);
            }

            var entities = items.Select(ToEntity).ToList();
            await database.Insertable(entities).ExecuteCommandAsync(cancellationToken);

            var ids = entities.Select(row => row.Id).ToList();
            await database.Ado.ExecuteCommandAsync(
                CompleteBatchSql,
                new List<SugarParameter>
                {
                    new("@batchId", clientBatchId),
                    new("@ids", string.Join(',', ids))
                });

            logger?.LogInformation("Todo batch {BatchId} created {Count} rows", clientBatchId, ids.Count);
            return new TodoBatchAddResult(true, ids);
        });
    }

    /// <summary>抢占批次号；主键冲突时不写任何东西，影响 0 行。</summary>
    private const string ClaimBatchSql = """
        INSERT INTO todo_batches (client_batch_id, created_at, result_ids)
        VALUES (@batchId, now(), '')
        ON CONFLICT (client_batch_id) DO NOTHING
        """;

    /// <summary>回填本批创建的待办 ID。</summary>
    private const string CompleteBatchSql = """
        UPDATE todo_batches SET result_ids = @ids WHERE client_batch_id = @batchId
        """;

    /// <summary>把逗号分隔的 ID 文本解析回列表；空串或非法项直接跳过。</summary>
    /// <param name="value">库里的文本。</param>
    /// <returns>解析出的 ID 列表。</returns>
    private static IReadOnlyList<Guid> ParseIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<Guid>();

        var ids = new List<Guid>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var id)) ids.Add(id);
        }

        return ids;
    }

    /// <summary>
    /// 覆盖写入一条待办的可变字段。
    ///
    /// <para>
    /// <b>为什么是显式 SQL 而不是 <c>Updateable.SetColumns</c></b>：表达式 API 会把可空
    /// <see cref="DateTimeOffset"/>? 参数推断成 <c>text</c>，PostgreSQL 立刻回
    /// <c>42804: column "last_fired_at" is of type timestamp with time zone but expression is of type text</c>。
    /// 这里给每个 timestamptz 参数显式标注 <see cref="System.Data.DbType.DateTimeOffset"/>，
    /// 与 <c>SqlSugarStudyRepository</c> 的处理方式保持一致。改动前请先读那段注释。
    /// </para>
    /// </summary>
    /// <param name="item">待写入的待办聚合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task UpdateAsync(TodoItem item, CancellationToken cancellationToken)
    {
        var entity = ToEntity(item);
        var parameters = new List<SugarParameter>
        {
            new("@id", entity.Id),
            new("@title", entity.Title),
            new("@notes", (object?)entity.Notes ?? DBNull.Value),
            new("@eventTime", entity.EventTime),
            new("@endTime", (object?)entity.EndTime ?? DBNull.Value),
            new("@leadMinutes", entity.LeadMinutes),
            new("@startDate", (object?)entity.StartDate ?? DBNull.Value),
            new("@repeatMode", entity.RepeatMode),
            new("@weekdays", (object?)entity.Weekdays ?? DBNull.Value),
            TimestampParameter("@nextRemindAt", entity.NextRemindAt),
            TimestampParameter("@lastFiredAt", entity.LastFiredAt),
            TimestampParameter("@lastCompletedAt", entity.LastCompletedAt),
            new("@enabled", entity.Enabled),
            new("@muted", entity.Muted),
            new("@priority", entity.Priority),
            new("@source", entity.Source),
            TimestampParameter("@updatedAt", entity.UpdatedAt)
        };

        await database.Ado.ExecuteCommandAsync(UpdateSql, parameters);
    }

    /// <summary>
    /// 覆盖写入待办的可变字段。所有 timestamptz 列都写成具名参数，由调用方提供显式类型。
    /// </summary>
    private const string UpdateSql = """
        UPDATE todos SET
            title = @title,
            notes = @notes,
            event_time = @eventTime,
            end_time = @endTime,
            lead_minutes = @leadMinutes,
            start_date = @startDate,
            repeat_mode = @repeatMode,
            weekdays = @weekdays,
            next_remind_at = @nextRemindAt,
            last_fired_at = @lastFiredAt,
            last_completed_at = @lastCompletedAt,
            enabled = @enabled,
            muted = @muted,
            priority = @priority,
            source = @source,
            updated_at = @updatedAt
        WHERE id = @id
        """;

    /// <summary>
    /// 构造 timestamptz 参数，并显式标注 <see cref="System.Data.DbType.DateTimeOffset"/>。
    /// 不加这一行 SqlSugar 会把可空瞬时当成 <c>text</c>，见 <see cref="UpdateAsync"/> 的说明。
    /// </summary>
    /// <param name="name">参数名（含 <c>@</c>）。</param>
    /// <param name="value">瞬时值；null 写 NULL。</param>
    /// <returns>带显式类型的参数。</returns>
    private static SugarParameter TimestampParameter(string name, DateTimeOffset? value) =>
        new(name, (object?)value ?? DBNull.Value) { DbType = System.Data.DbType.DateTimeOffset };

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await database.Deleteable<TodoSchemaEntity>()
            .Where(item => item.Id == id)
            .ExecuteCommandAsync(cancellationToken);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<TodoItem>> ListDueAsync(
        DateTimeOffset nowUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<TodoSchemaEntity>()
            .Where(item => item.Enabled && item.NextRemindAt != null && item.NextRemindAt <= nowUtc)
            .OrderBy(item => item.NextRemindAt, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);

        return rows.Select(ToDomain).ToList();
    }

    /// <summary>
    /// 装载已排定未来提醒的待办（按提醒时刻升序）。调度器只取堆顶，故 <paramref name="limit"/> 常为 1。
    /// </summary>
    /// <param name="limit">最多返回多少条。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已启用且有待提醒时刻的待办。</returns>
    public async Task<IReadOnlyList<TodoItem>> ListScheduledAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<TodoSchemaEntity>()
            .Where(item => item.Enabled && item.NextRemindAt != null)
            .OrderBy(item => item.NextRemindAt, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);

        return rows.Select(ToDomain).ToList();
    }

    /// <summary>
    /// 原子推进提醒时刻。以 <c>next_remind_at</c> 未变为条件，靠受影响行数判断是否抢到本次响铃。
    ///
    /// <para>
    /// 与 <see cref="UpdateAsync"/> 同理，这里必须是显式 SQL + 显式 <c>DbType</c>：
    /// 表达式 API 会把可空 <see cref="DateTimeOffset"/> 参数化成 <c>text</c>。
    /// </para>
    /// </summary>
    /// <param name="id">待办 ID。</param>
    /// <param name="occurrence">本次响铃对应的提醒时刻（CAS 条件）。</param>
    /// <param name="nextRemindAt">推进后的下一次提醒时刻；一次性待办为 null。</param>
    /// <param name="firedAt">本次响铃时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>是否由本次调用完成推进。</returns>
    public async Task<bool> TryAdvanceAsync(
        Guid id,
        DateTimeOffset occurrence,
        DateTimeOffset? nextRemindAt,
        DateTimeOffset firedAt,
        CancellationToken cancellationToken)
    {
        var parameters = new List<SugarParameter>
        {
            new("@id", id),
            new("@occurrence", Utc(occurrence)) { DbType = System.Data.DbType.DateTimeOffset },
            TimestampParameter("@nextRemindAt", Utc(nextRemindAt)),
            TimestampParameter("@firedAt", Utc(firedAt))
        };

        var affected = await database.Ado.ExecuteCommandAsync(AdvanceSql, parameters);
        return affected > 0;
    }

    /// <summary>
    /// CAS 推进提醒：只有 <c>next_remind_at</c> 仍等于本次的 <c>occurrence</c> 时才更新。
    /// </summary>
    private const string AdvanceSql = """
        UPDATE todos SET
            next_remind_at = @nextRemindAt,
            last_fired_at = @firedAt,
            updated_at = @firedAt
        WHERE id = @id
          AND next_remind_at = @occurrence
        """;

    private static TodoItem ToDomain(TodoSchemaEntity entity) =>
        TodoItem.Restore(
            entity.Id,
            entity.Title,
            entity.Notes,
            ParseTime(entity.EventTime, TimeOnly.MinValue),
            entity.EndTime is null ? null : ParseTime(entity.EndTime, TimeOnly.MinValue),
            entity.LeadMinutes,
            ParseDate(entity.StartDate),
            string.IsNullOrWhiteSpace(entity.RepeatMode) ? TodoRepeatModes.None : entity.RepeatMode,
            ParseWeekdays(entity.Weekdays),
            entity.NextRemindAt,
            entity.LastFiredAt,
            entity.LastCompletedAt,
            entity.Enabled,
            entity.Muted,
            entity.Priority,
            string.IsNullOrWhiteSpace(entity.Source) ? TodoSources.Manual : entity.Source,
            entity.CreatedAt,
            entity.UpdatedAt);

    private static TodoSchemaEntity ToEntity(TodoItem item) => new()
    {
        Id = item.Id,
        Title = item.Title,
        Notes = item.Notes,
        EventTime = FormatTime(item.EventTime),
        EndTime = item.EndTime is { } end ? FormatTime(end) : null,
        LeadMinutes = item.LeadMinutes,
        StartDate = FormatDate(item.StartDate),
        RepeatMode = item.RepeatMode,
        Weekdays = FormatWeekdays(item.Weekdays),
        // timestamptz 只接受偏移 0：这里统一归一，任何调用方忘了转 UTC 也不会炸。
        NextRemindAt = Utc(item.NextRemindAt),
        LastFiredAt = Utc(item.LastFiredAt),
        LastCompletedAt = Utc(item.LastCompletedAt),
        Enabled = item.Enabled,
        Muted = item.Muted,
        Priority = item.Priority,
        Source = item.Source,
        CreatedAt = Utc(item.CreatedAt),
        UpdatedAt = Utc(item.UpdatedAt)
    };

    /// <summary>把可空瞬时归一成 UTC；null 透传。</summary>
    /// <param name="value">待归一的瞬时。</param>
    /// <returns>偏移为 0 的瞬时。</returns>
    internal static DateTimeOffset? Utc(DateTimeOffset? value) => value?.ToUniversalTime();

    /// <summary>把瞬时归一成 UTC。</summary>
    /// <param name="value">待归一的瞬时。</param>
    /// <returns>偏移为 0 的瞬时。</returns>
    internal static DateTimeOffset Utc(DateTimeOffset value) => value.ToUniversalTime();

    /// <summary>把 <c>HH:mm</c> 解析成 <see cref="TimeOnly"/>；解析失败时返回兜底值（脏数据不该让整表读不出来）。</summary>
    /// <param name="value">库里的文本。</param>
    /// <param name="fallback">解析失败时的返回值。</param>
    /// <returns>解析结果或兜底值。</returns>
    internal static TimeOnly ParseTime(string? value, TimeOnly fallback) =>
        TimeOnly.TryParseExact(value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : fallback;

    /// <summary>把 <see cref="TimeOnly"/> 格式化成 <c>HH:mm</c>。</summary>
    /// <param name="value">时刻。</param>
    /// <returns>两位补零的 24 小时制文本。</returns>
    internal static string FormatTime(TimeOnly value) => value.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>把 <c>yyyy-MM-dd</c> 解析成 <see cref="DateOnly"/>；空或非法返回 null。</summary>
    /// <param name="value">库里的文本。</param>
    /// <returns>日期或 null。</returns>
    internal static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    /// <summary>把 <see cref="DateOnly"/> 格式化成 <c>yyyy-MM-dd</c>；null 透传。</summary>
    /// <param name="value">日期。</param>
    /// <returns>ISO 日期文本或 null。</returns>
    internal static string? FormatDate(DateOnly? value) =>
        value?.ToString(DateFormat, CultureInfo.InvariantCulture);

    /// <summary>把 ISO 星期集合格式化成逗号分隔文本；空集合写 null。</summary>
    /// <param name="weekdays">ISO 星期集合。</param>
    /// <returns>如 <c>1,2,3,4,5</c>；空集合为 null。</returns>
    internal static string? FormatWeekdays(IReadOnlyList<int> weekdays) =>
        weekdays.Count == 0 ? null : string.Join(',', weekdays.Distinct().Order());

    /// <summary>解析逗号分隔的 ISO 星期文本，忽略非法项与重复项。</summary>
    /// <param name="value">库里的文本。</param>
    /// <returns>升序去重的合法星期集合。</returns>
    internal static IReadOnlyList<int> ParseWeekdays(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<int>();

        var days = new List<int>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day)
                && day is >= TodoItem.MinIsoWeekday and <= TodoItem.MaxIsoWeekday)
            {
                days.Add(day);
            }
        }

        return days.Distinct().Order().ToArray();
    }
}
