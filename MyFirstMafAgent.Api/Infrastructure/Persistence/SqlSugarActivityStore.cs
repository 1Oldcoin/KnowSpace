using System.Data;
using System.Globalization;
using MyFirstMafAgent.Api.Domain.Knowledge;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 活跃度数据的只读查询：资料 / 笔记 / 提问（含按引用反查专题）/ 专题 / 打卡。
///
/// <para>
/// <b>为什么时间一律取 epoch 毫秒</b>：查询侧本项目在 <c>date</c>、<c>time</c> 与可空
/// <c>DateTimeOffset</c> 上踩过 Npgsql 映射坑（见 <c>docs/TODO-PLAN.md</c> §2.4）。
/// 把时间转成 <c>bigint</c> 再在 C# 里还原，是唯一不需要赌驱动类型推断的写法。
/// 写入方向不做任何事——这个类只读。
/// </para>
/// <para>
/// <b>为什么资料一次性全取</b>：提问的专题归属要按"答案引用了哪些资料"反查，
/// 被引用的资料可能早于统计窗口。个人知识库量级（万级以下）下取 <c>id / topic_id / created_at / status</c>
/// 四列是可接受的；单个库超过十万份资料时应改成先收集被引用 ID 再批量查。
/// </para>
/// </summary>
/// <param name="database">SqlSugar 作用域。</param>
public sealed class SqlSugarActivityStore(SqlSugarScope database) : IActivityQuery
{
    /// <summary>资料：按知识库全取（见类注释里的量级说明）。</summary>
    private const string DocumentSql = """
        SELECT id AS "Id", topic_id AS "TopicId", status AS "Status",
               (EXTRACT(EPOCH FROM created_at) * 1000)::bigint AS "AtMs"
        FROM kb_documents
        WHERE knowledge_base_id = @kb
        """;

    /// <summary>笔记：窗口内的；同时取引用资料 ID 用于"没归专题但引用了有专题的资料"的兜底归属。</summary>
    private const string NoteSql = """
        SELECT topic_id AS "TopicId", source_document_ids AS "SourceDocumentIds",
               (EXTRACT(EPOCH FROM created_at) * 1000)::bigint AS "AtMs"
        FROM kb_notes
        WHERE knowledge_base_id = @kb AND created_at >= @from
        """;

    /// <summary>
    /// 提问：用户消息 + **同会话中紧随其后的助手消息**的引用。
    ///
    /// <para>
    /// 用 LATERAL 取"下一条助手消息"而不是按时间戳匹配：同一秒内可能连续写入多条，
    /// 只有 <c>id &gt; um.id</c> 才能稳定表达"这条回答对应这个问题"。
    /// </para>
    /// </summary>
    private const string QuestionSql = """
        SELECT (EXTRACT(EPOCH FROM um.created_at) * 1000)::bigint AS "AtMs",
               am.citations AS "Citations"
        FROM knowledge_chat_messages um
        JOIN knowledge_chat_sessions s ON s.id = um.session_id
        LEFT JOIN LATERAL (
            SELECT m2.citations
            FROM knowledge_chat_messages m2
            WHERE m2.session_id = um.session_id AND m2.id > um.id AND m2.role = 'assistant'
            ORDER BY m2.id
            LIMIT 1
        ) am ON TRUE
        WHERE s.knowledge_base_id = @kb AND um.role = 'user' AND um.created_at >= @from
        """;

    /// <summary>专题清单。</summary>
    private const string TopicSql = """
        SELECT id AS "Id", name AS "Name" FROM kb_topics WHERE knowledge_base_id = @kb
        """;

    /// <summary>打卡：全库口径（<c>study_checkins</c> 没有知识库维度，也没有专题维度）。</summary>
    private const string CheckinSql = """
        SELECT COALESCE(SUM(minutes), 0)::bigint AS "Minutes",
               COUNT(*) FILTER (WHERE minutes > 0)::bigint AS "ActiveDays"
        FROM study_checkins
        WHERE checkin_date >= CAST(@fromDate AS date)
        """;

    /// <summary>知识库是否存在。</summary>
    private const string KnowledgeBaseSql = "SELECT COUNT(*)::int FROM kb_knowledge_bases WHERE id = @kb";

    /// <inheritdoc/>
    public async Task<ActivityRawData> LoadAsync(
        Guid knowledgeBaseId,
        int windowDays,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var knowledgeBaseParameter = new SugarParameter("@kb", knowledgeBaseId);
        var existsRows = await database.Ado.SqlQueryAsync<int>(
            KnowledgeBaseSql, knowledgeBaseParameter).ConfigureAwait(false);
        if (existsRows.Count == 0 || existsRows[0] == 0) return ActivityRawData.Missing;

        var days = Math.Clamp(windowDays, 1, 365);
        var from = now.AddDays(-(2 * days));
        // 打卡是 date 列，用字符串 + CAST 传参（既有做法，避免驱动把日期解释成带时区的瞬时）。
        var fromDate = DateOnly
            .FromDateTime(TimeZoneInfo.ConvertTime(from, TimeZoneInfo.Local).DateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var documentRows = await database.Ado
            .SqlQueryAsync<DocumentRow>(DocumentSql, knowledgeBaseParameter).ConfigureAwait(false);
        var topicRows = await database.Ado
            .SqlQueryAsync<TopicRow>(TopicSql, knowledgeBaseParameter).ConfigureAwait(false);
        var noteParameters = new[]
        {
            new SugarParameter("@kb", knowledgeBaseId),
            // 显式指定 DbType：SqlSugar 与 System.Data 都有 DbType 类型（这里必须写全名），
            // 且不指定时驱动可能把带偏移的时间当成 DateTime 传，落到 timestamptz 上会差 8 小时。
            new SugarParameter("@from", from) { DbType = System.Data.DbType.DateTimeOffset }
        };
        var noteRows = await database.Ado
            .SqlQueryAsync<NoteRow>(NoteSql, noteParameters).ConfigureAwait(false);
        var questionRows = await database.Ado
            .SqlQueryAsync<QuestionRow>(QuestionSql, noteParameters).ConfigureAwait(false);
        var checkinRows = await database.Ado
            .SqlQueryAsync<CheckinRow>(CheckinSql, new SugarParameter("@fromDate", fromDate)).ConfigureAwait(false);

        var documentTopics = new Dictionary<Guid, Guid?>(documentRows.Count);
        var events = new List<ActivityEvent>(documentRows.Count + noteRows.Count + questionRows.Count);
        foreach (var row in documentRows)
        {
            documentTopics[row.Id] = row.TopicId;
            // 处理失败的资料从没变成知识，不计入活跃度；排队中的算（用户确实存了）。
            if (row.Status == "Failed") continue;
            AddEvent(events, row.AtMs, row.TopicId, ActivityKind.Document);
        }

        foreach (var row in noteRows)
        {
            AddEvent(events, row.AtMs, row.TopicId ?? ActivityAttribution.ResolveSourceTopic(row.SourceDocumentIds, documentTopics), ActivityKind.Note);
        }

        foreach (var row in questionRows)
        {
            AddEvent(events, row.AtMs, ActivityAttribution.ResolveCitationTopic(row.Citations, documentTopics), ActivityKind.Question);
        }

        var topics = topicRows
            .Select(row => new TopicRef(row.Id, row.Name ?? string.Empty))
            .ToList();

        var checkin = checkinRows.Count == 0 ? null : checkinRows[0];
        return new ActivityRawData(
            events,
            topics,
            checkin is null ? 0 : ToInt(checkin.Minutes),
            checkin is null ? 0 : ToInt(checkin.ActiveDays),
            true);
    }

    /// <summary>把 epoch 毫秒还原成时间并加入活动列表；非法时间戳直接跳过。</summary>
    /// <param name="events">目标列表。</param>
    /// <param name="atMs">epoch 毫秒。</param>
    /// <param name="topicId">归属专题。</param>
    /// <param name="kind">信号类型。</param>
    private static void AddEvent(List<ActivityEvent> events, long atMs, Guid? topicId, ActivityKind kind)
    {
        if (atMs <= 0) return;
        events.Add(new ActivityEvent(DateTimeOffset.FromUnixTimeMilliseconds(atMs), topicId, kind));
    }

    /// <summary>bigint → int，超范围时饱和而不是溢出。</summary>
    /// <param name="value">原始值。</param>
    /// <returns>饱和后的 int。</returns>
    private static int ToInt(long value) => (int)Math.Clamp(value, 0, int.MaxValue);

    /// <summary><c>kb_documents</c> 的读取行。</summary>
    private sealed class DocumentRow
    {
        /// <summary>资料 ID。</summary>
        public Guid Id { get; set; }

        /// <summary>归属专题。</summary>
        public Guid? TopicId { get; set; }

        /// <summary>状态文本（Queued / Processing / Ready / Failed）。</summary>
        public string? Status { get; set; }

        /// <summary>创建时间，epoch 毫秒。</summary>
        public long AtMs { get; set; }
    }

    /// <summary><c>kb_notes</c> 的读取行。</summary>
    private sealed class NoteRow
    {
        /// <summary>归属专题。</summary>
        public Guid? TopicId { get; set; }

        /// <summary>引用资料 ID 文本（<c>guid:N</c> 空格分隔）。</summary>
        public string? SourceDocumentIds { get; set; }

        /// <summary>创建时间，epoch 毫秒。</summary>
        public long AtMs { get; set; }
    }

    /// <summary>用户提问（含对应答案的引用）。</summary>
    private sealed class QuestionRow
    {
        /// <summary>提问时间，epoch 毫秒。</summary>
        public long AtMs { get; set; }

        /// <summary>紧随其后的助手消息的引用 JSON。</summary>
        public string? Citations { get; set; }
    }

    /// <summary><c>kb_topics</c> 的读取行。</summary>
    private sealed class TopicRow
    {
        /// <summary>专题 ID。</summary>
        public Guid Id { get; set; }

        /// <summary>专题名称。</summary>
        public string? Name { get; set; }
    }

    /// <summary>打卡汇总行。</summary>
    private sealed class CheckinRow
    {
        /// <summary>窗口内总分钟数。</summary>
        public long Minutes { get; set; }

        /// <summary>窗口内有打卡的天数。</summary>
        public long ActiveDays { get; set; }
    }
}
