namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>向量运算的纯函数（只用于图谱的相似边，不改任何既有检索路径）。</summary>
public static class GraphVectors
{
    /// <summary>
    /// 余弦相似度。
    /// </summary>
    /// <param name="left">左向量。</param>
    /// <param name="right">右向量。</param>
    /// <returns>-1~1；任一向量为空、维度不一致或模长为 0 时返回 0（视为"无法比较"，不是"完全相反"）。</returns>
    public static double Cosine(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        if (left.Count == 0 || left.Count != right.Count) return 0;

        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var index = 0; index < left.Count; index++)
        {
            double a = left[index], b = right[index];
            dot += a * b;
            leftNorm += a * a;
            rightNorm += b * b;
        }

        if (leftNorm <= 0 || rightNorm <= 0) return 0;
        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    /// <summary>把向量归一化成单位长度；零向量原样返回。</summary>
    /// <param name="values">向量。</param>
    /// <returns>归一化后的新数组。</returns>
    public static float[] Normalize(IReadOnlyList<float> values)
    {
        var result = new float[values.Count];
        double sum = 0;
        for (var index = 0; index < values.Count; index++)
        {
            double value = values[index];
            sum += value * value;
        }

        if (sum <= 0)
        {
            for (var index = 0; index < values.Count; index++) result[index] = values[index];
            return result;
        }

        var scale = (float)(1 / Math.Sqrt(sum));
        for (var index = 0; index < values.Count; index++) result[index] = (float)(values[index] * scale);
        return result;
    }
}

/// <summary>
/// 把原始数据拼成知识图谱：裁剪节点、算三类边、生成口径提示。
///
/// <para>
/// 全流程纯计算：不读数据库、不取当前时间、时区无关。这样"节点被谁挤掉了""相似边为什么没画"
/// 这类问题都能靠穷举测试钉住，而不是靠连真库看现象。
/// </para>
/// </summary>
public static class GraphBuilder
{
    /// <summary>节点总数上限（含专题）。再多浏览器也画不清，性能会拖垮交互。</summary>
    public const int MaxNodes = 250;

    /// <summary>相似边的默认阈值。低于它的两份资料只在措辞上接近，连起来反而掩盖真实结构。</summary>
    public const double DefaultSimilarityThreshold = 0.72;

    /// <summary>每个节点最多几条相似边。不加限制会形成一张"谁都连着谁"的毛线球。</summary>
    public const int MaxSimilarNeighbors = 3;

    /// <summary>节点标签的最大长度，超出截断。</summary>
    public const int MaxLabelLength = 42;

    /// <summary>副标题的最大长度。</summary>
    public const int MaxSubtitleLength = 80;

    /// <summary><see cref="GraphBuilder"/> 的可调参数。</summary>
    /// <param name="MaxNodes">节点上限。</param>
    /// <param name="SimilarityThreshold">相似边阈值（0~1），≤0 或 ≥1 会被夹回默认值。</param>
    /// <param name="MaxSimilarNeighbors">每个节点最多几条相似边。</param>
    public sealed record GraphOptions(
        int MaxNodes = GraphBuilder.MaxNodes,
        double SimilarityThreshold = DefaultSimilarityThreshold,
        int MaxSimilarNeighbors = GraphBuilder.MaxSimilarNeighbors)
    {
        /// <summary>规范化：把越界参数夹回可用范围，避免调用方传入 0 或 5 导致空图或毛线球。</summary>
        /// <returns>规范化后的选项。</returns>
        public GraphOptions Normalized()
        {
            var threshold = SimilarityThreshold is > 0 and < 1 ? SimilarityThreshold : DefaultSimilarityThreshold;
            return new GraphOptions(
                Math.Clamp(MaxNodes, 10, 1000),
                threshold,
                Math.Clamp(MaxSimilarNeighbors, 1, 10));
        }
    }

    /// <summary>
    /// 构建图谱。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="raw">原始数据。</param>
    /// <param name="options">可调参数；为 null 用默认值。</param>
    /// <param name="now">生成时间。</param>
    /// <returns>图谱（节点已裁剪、边已计算、提示已生成）。</returns>
    public static KnowledgeGraph Build(
        Guid knowledgeBaseId,
        KnowledgeGraphRawData raw,
        GraphOptions? options,
        DateTimeOffset now)
    {
        var settings = (options ?? new GraphOptions()).Normalized();
        var notes = RawOrEmpty(raw.Notes);
        var documents = RawOrEmpty(raw.Documents);
        var topics = RawOrEmpty(raw.Topics);
        var topicIds = new HashSet<Guid>();
        foreach (var topic in topics) topicIds.Add(topic.Id);

        // 预算分配：专题先占位（它们是骨架，且数量少）；实体其次（用户可能抽了几百个）；
        // 笔记优先级高于资料——笔记携带引用边，是图里唯一"人明确说过"的关系。
        var topicBudget = Math.Min(topics.Count, settings.MaxNodes / 4);
        var entities = raw.Entities ?? [];

        // 实体最多占 1/6 画布：它们数量多、彼此关系弱，占太多会把资料和笔记挤出去。
        // 实体为空时预算为 0，所以既有的"只有资料/笔记"的图不会因为引入 N5 而变小。
        var entityBudget = entities.Count == 0
            ? 0
            : Math.Min(entities.Count, Math.Max(1, settings.MaxNodes / 6));

        var remaining = Math.Max(1, settings.MaxNodes - topicBudget - entityBudget);
        var noteBudget = Math.Min(notes.Count, Math.Max(1, remaining / 2));
        var documentBudget = Math.Max(1, remaining - noteBudget);

        var keptNotes = notes
            .OrderByDescending(note => note.UpdatedAt)
            .Take(noteBudget)
            .ToList();

        // 有引用的资料必须留下来：把被引用的资料裁掉，笔记上那条边就凭空消失，
        // 用户会觉得"我刚建的引用不见了"。
        var citedIds = new HashSet<Guid>();
        foreach (var note in keptNotes)
        foreach (var documentId in note.SourceDocumentIds)
            citedIds.Add(documentId);

        var keptDocuments = documents
            .OrderByDescending(document => citedIds.Contains(document.Id))
            .ThenByDescending(document => document.UpdatedAt)
            .Take(documentBudget)
            .ToList();

        var keptTopicIds = ResolveTopics(topics, keptDocuments, keptNotes, topicBudget);
        var maxChunks = keptDocuments.Count == 0 ? 1 : Math.Max(1, keptDocuments.Max(document => document.ChunkCount));

        // 先把所有节点建完，再统一算边。
        // 曾经把笔记放在算完归属边之后插入，结果所有笔记都丢了「属于哪个专题」那条边——
        // 这种错误不会报错，只会在图上少一批线，所以顺序必须写死且被测试覆盖。
        var nodes = new List<KnowledgeGraphNode>(keptDocuments.Count + keptNotes.Count + keptTopicIds.Count);
        var nodesById = new Dictionary<Guid, KnowledgeGraphNode>();

        foreach (var topic in topics)
        {
            if (!keptTopicIds.Contains(topic.Id)) continue;
            AddNode(nodes, nodesById, new KnowledgeGraphNode(
                topic.Id,
                GraphNodeKinds.Topic,
                Truncate(topic.Name, MaxLabelLength)!,
                null,
                null,
                1,
                now));
        }

        foreach (var document in keptDocuments)
        {
            var topicId = document.TopicId is { } id && keptTopicIds.Contains(id) ? (Guid?)id : null;
            var weight = Math.Clamp((double)document.ChunkCount / maxChunks, 0.15, 1);
            AddNode(nodes, nodesById, new KnowledgeGraphNode(
                document.Id,
                GraphNodeKinds.Document,
                Truncate(document.FileName, MaxLabelLength)!,
                Truncate(FirstSentence(document.Summary), MaxSubtitleLength),
                topicId,
                weight,
                document.UpdatedAt));
        }

        // 笔记的节点大小取决于它引用了多少份（都在图里的）资料。
        var maxCitations = 1;
        var noteCitationCounts = new Dictionary<Guid, int>(keptNotes.Count);
        foreach (var note in keptNotes)
        {
            var count = 0;
            foreach (var documentId in note.SourceDocumentIds)
            {
                if (nodesById.ContainsKey(documentId)) count++;
            }

            noteCitationCounts[note.Id] = count;
            if (count > maxCitations) maxCitations = count;
        }

        foreach (var note in keptNotes)
        {
            var citations = noteCitationCounts.GetValueOrDefault(note.Id);
            var weight = Math.Clamp(0.4 + (0.6 * citations / maxCitations), 0.4, 1);
            var topicId = note.TopicId is { } id && keptTopicIds.Contains(id) ? (Guid?)id : null;
            AddNode(nodes, nodesById, new KnowledgeGraphNode(
                note.Id,
                GraphNodeKinds.Note,
                Truncate(note.Title, MaxLabelLength) ?? "（无标题笔记）",
                Truncate(note.Category, MaxSubtitleLength),
                topicId,
                weight,
                note.UpdatedAt));
        }

        var edges = new List<KnowledgeGraphEdge>();

        // 实体节点只画"它在图里的资料里确实出现过"的那些。
        // 否则会出现一堆没有任何连线的浮游节点——比不画更干扰阅读。
        var keptDocumentIds = new HashSet<Guid>(keptDocuments.Select(document => document.Id));
        var keptEntities = entities
            .Where(entity => entity.DocumentIds.Any(keptDocumentIds.Contains))
            .OrderByDescending(entity => entity.DocumentCount)
            .ThenByDescending(entity => entity.MentionCount)
            .ThenBy(entity => entity.Name, StringComparer.Ordinal)
            .Take(entityBudget)
            .ToList();

        var maxMentions = keptEntities.Count == 0 ? 1 : Math.Max(1, keptEntities.Max(entity => entity.MentionCount));
        foreach (var entity in keptEntities)
        {
            // 实体节点永久不挂在专题下：实体是资料里的概念，不是用户归的类。
            // 硬把它塞进专题会让人以为"这个专题包含这个概念"，而实际上它可能出现在任何资料里。
            var weight = Math.Clamp(0.25 + (0.55 * entity.MentionCount / maxMentions), 0.25, 0.8);
            AddNode(nodes, nodesById, new KnowledgeGraphNode(
                entity.Id,
                GraphNodeKinds.Entity,
                Truncate(entity.Name, MaxLabelLength) ?? "（未命名）",
                Truncate(entity.Kind, MaxSubtitleLength),
                null,
                weight,
                now));
        }

        // 归属边：节点 → 专题。
        foreach (var node in nodes)
        {
            if (node.Kind == GraphNodeKinds.Topic || node.TopicId is not { } topicId) continue;
            if (!nodesById.ContainsKey(topicId)) continue;
            edges.Add(new KnowledgeGraphEdge(node.Id, topicId, GraphEdgeKinds.Topic, 1));
        }

        // 引用边：笔记 → 资料。只画两端都在图里的边，避免悬空端点。
        foreach (var note in keptNotes)
        {
            foreach (var documentId in note.SourceDocumentIds)
            {
                if (!nodesById.ContainsKey(documentId)) continue;
                edges.Add(new KnowledgeGraphEdge(note.Id, documentId, GraphEdgeKinds.Citation, 1));
            }
        }

        var similarEdges = BuildSimilarityEdges(keptDocuments, nodesById, settings);
        edges.AddRange(similarEdges);

        // 提及边：实体 → 资料。
        foreach (var entity in keptEntities)
        {
            foreach (var documentId in entity.DocumentIds)
            {
                if (!nodesById.ContainsKey(documentId)) continue;
                edges.Add(new KnowledgeGraphEdge(entity.Id, documentId, GraphEdgeKinds.Mention, 1));
            }
        }

        // 共现边：两个实体在多份资料里一起出现。共现对数在 SQL 里已经聚好，
        // 这里只负责把权重算成 0~1 并做"每个实体最多 K 条"的裁剪。
        var cooccurrenceEdges = BuildCooccurrenceEdges(raw.Cooccurrences ?? [], keptEntities, nodesById);
        edges.AddRange(cooccurrenceEdges);

        // 统一排序，保证同一份数据的输出顺序稳定，前端力导向布局才可复现。
        nodes.Sort(static (left, right) =>
        {
            var byKind = KindOrder(left.Kind).CompareTo(KindOrder(right.Kind));
            return byKind != 0 ? byKind : right.UpdatedAt.CompareTo(left.UpdatedAt);
        });

        var limits = new KnowledgeGraphLimits(
            settings.MaxNodes,
            Math.Max(raw.TotalDocuments, documents.Count),
            keptDocuments.Count,
            Math.Max(raw.TotalNotes, notes.Count),
            keptNotes.Count,
            settings.SimilarityThreshold,
            raw.ActiveIndexId,
            similarEdges.Count,
            Math.Max(raw.TotalEntities, entities.Count),
            keptEntities.Count,
            cooccurrenceEdges.Count);

        return new KnowledgeGraph(
            knowledgeBaseId,
            now,
            nodes,
            edges,
            limits,
            BuildHints(nodes, edges, limits));
    }

    /// <summary>节点类型的稳定排序权重。</summary>
    /// <param name="kind">节点类型。</param>
    /// <returns>排序键：专题在前、资料居中、笔记其次、实体最后。</returns>
    private static int KindOrder(string kind) => kind switch
    {
        GraphNodeKinds.Topic => 0,
        GraphNodeKinds.Document => 1,
        GraphNodeKinds.Note => 2,
        _ => 3
    };

    /// <summary>
    /// 计算实体之间的共现边。
    ///
    /// <para>
    /// 权重用两个实体的「资料集合」余弦：<c>共享资料数 / sqrt(|A| × |B|)</c>。
    /// 这样它天然落在 0~1，且不会因为某个实体出现在所有资料里就把它和所有东西都连成一片
    /// （那种"到处都有"的概念本来就不该成为桥梁）。
    /// </para>
    ///
    /// <para>
    /// <b>只看是否同处一份资料，不看同处一个切片</b>：切片是技术切分，边界经常落在半句话中间；
    /// 按切片算共现会把"其实反复一起讨论"的两件事判成不相关。
    /// </para>
    ///
    /// <para>
    /// 共享资料数与各自的资料总数由 SQL 提供（<see cref="EntityCooccurrence"/> 与
    /// <see cref="GraphEntity.DocumentCount"/>），所以权重是<b>全库口径</b>，
    /// 不会因为节点被裁剪而变化——否则同一个概念在不同缩放下看起来关系强弱不同。
    /// </para>
    /// </summary>
    /// <param name="cooccurrences">SQL 聚合出的共现对。</param>
    /// <param name="entities">已画进图里的实体。</param>
    /// <param name="nodesById">已插入的节点（用于过滤悬空端点）。</param>
    /// <returns>共现边。</returns>
    private static List<KnowledgeGraphEdge> BuildCooccurrenceEdges(
        IReadOnlyList<EntityCooccurrence> cooccurrences,
        IReadOnlyList<GraphEntity> entities,
        Dictionary<Guid, KnowledgeGraphNode> nodesById)
    {
        if (cooccurrences.Count == 0) return [];

        var documentCounts = new Dictionary<Guid, int>(entities.Count);
        foreach (var entity in entities) documentCounts[entity.Id] = entity.DocumentCount;

        var candidates = new List<(Guid Left, Guid Right, double Weight)>();
        foreach (var pair in cooccurrences)
        {
            // 两端都必须真的画进了图里，否则就是悬空边（cytoscape 会静默丢掉整批 elements）。
            if (!nodesById.ContainsKey(pair.Left) || !nodesById.ContainsKey(pair.Right)) continue;
            if (pair.SharedDocuments <= 0) continue;

            var leftCount = documentCounts.GetValueOrDefault(pair.Left);
            var rightCount = documentCounts.GetValueOrDefault(pair.Right);
            if (leftCount <= 0 || rightCount <= 0) continue;

            var denominator = Math.Sqrt((double)leftCount * rightCount);
            if (denominator <= 0) continue;

            candidates.Add((pair.Left, pair.Right, pair.SharedDocuments / denominator));
        }

        if (candidates.Count == 0) return [];

        // 先连最紧密的；每个实体最多连 K 条，避免"谁都与谁相连"的毛线球。
        candidates.Sort(static (left, right) => right.Weight.CompareTo(left.Weight));

        var degree = new Dictionary<Guid, int>();
        var edges = new List<KnowledgeGraphEdge>(candidates.Count);
        foreach (var (left, right, weight) in candidates)
        {
            if (degree.GetValueOrDefault(left) >= EntityLimits.MaxCooccurrenceNeighbors) continue;
            if (degree.GetValueOrDefault(right) >= EntityLimits.MaxCooccurrenceNeighbors) continue;

            degree[left] = degree.GetValueOrDefault(left) + 1;
            degree[right] = degree.GetValueOrDefault(right) + 1;
            edges.Add(new KnowledgeGraphEdge(left, right, GraphEdgeKinds.Cooccurrence, Math.Round(weight, 4)));
        }

        return edges;
    }

    /// <summary>
    /// 决定画哪些专题：有节点挂在下面的专题必留；剩下的名额按最近活动补齐（含空专题——
    /// "这个专题只有标题没有内容"本身就是要看见的信息）。
    /// </summary>
    /// <param name="topics">全部专题。</param>
    /// <param name="documents">保留的资料。</param>
    /// <param name="notes">保留的笔记。</param>
    /// <param name="budget">最多画几个专题。</param>
    /// <returns>保留的专题 ID 集合。</returns>
    private static HashSet<Guid> ResolveTopics(
        IReadOnlyList<TopicRef> topics,
        IReadOnlyList<GraphDocument> documents,
        IReadOnlyList<GraphNote> notes,
        int budget)
    {
        var used = new HashSet<Guid>();
        foreach (var document in documents)
            if (document.TopicId is { } id) used.Add(id);
        foreach (var note in notes)
            if (note.TopicId is { } id) used.Add(id);

        var kept = new HashSet<Guid>();
        foreach (var topic in topics)
            if (used.Contains(topic.Id) && kept.Count < budget) kept.Add(topic.Id);

        // 名额还有剩就补空专题，让"空壳专题"在图上也可见。
        foreach (var topic in topics)
        {
            if (kept.Count >= budget) break;
            kept.Add(topic.Id);
        }

        return kept;
    }

    /// <summary>
    /// 计算资料之间的相似边。
    ///
    /// <para>
    /// 用按资料重心（全部切片向量的归一化平均）+ 贪心 top-K：不设 K 会得到一张毛线球，
    /// 而"毛线球"等于没有信息。K 与阈值都可以由配置调，但默认值经过考虑：
    /// 3 个邻居足以看出簇，又不会让每个节点都连成一片。
    /// </para>
    /// </summary>
    /// <param name="documents">保留的资料。</param>
    /// <param name="nodesById">已插入的节点（用于过滤悬空端点）。</param>
    /// <param name="options">规范化后的参数。</param>
    /// <returns>相似边。</returns>
    private static List<KnowledgeGraphEdge> BuildSimilarityEdges(
        IReadOnlyList<GraphDocument> documents,
        Dictionary<Guid, KnowledgeGraphNode> nodesById,
        GraphOptions options)
    {
        var withVectors = documents
            .Where(document => document.Centroid is { Length: > 0 } && nodesById.ContainsKey(document.Id))
            .ToList();

        if (withVectors.Count < 2) return [];

        var candidates = new List<(Guid Left, Guid Right, double Similarity)>();
        for (var i = 0; i < withVectors.Count; i++)
        {
            for (var j = i + 1; j < withVectors.Count; j++)
            {
                var similarity = GraphVectors.Cosine(withVectors[i].Centroid!, withVectors[j].Centroid!);
                if (similarity < options.SimilarityThreshold) continue;
                candidates.Add((withVectors[i].Id, withVectors[j].Id, similarity));
            }
        }

        if (candidates.Count == 0) return [];

        // 先连最像的：同样的名额下，优先保留高相似度的边。
        candidates.Sort(static (left, right) => right.Similarity.CompareTo(left.Similarity));

        var degree = new Dictionary<Guid, int>();
        var edges = new List<KnowledgeGraphEdge>(candidates.Count);
        foreach (var (left, right, similarity) in candidates)
        {
            if (degree.GetValueOrDefault(left) >= options.MaxSimilarNeighbors) continue;
            if (degree.GetValueOrDefault(right) >= options.MaxSimilarNeighbors) continue;

            degree[left] = degree.GetValueOrDefault(left) + 1;
            degree[right] = degree.GetValueOrDefault(right) + 1;
            edges.Add(new KnowledgeGraphEdge(left, right, GraphEdgeKinds.Similar, Math.Round(similarity, 4)));
        }

        return edges;
    }

    /// <summary>提示条数上限。见 <see cref="BuildHints"/> 的顺序说明。</summary>
    private const int MaxHints = 5;

    /// <summary>生成口径提示："图上少了什么"必须说出来，否则用户会把截断当成全貌。</summary>
    /// <param name="nodes">节点。</param>
    /// <param name="edges">边。</param>
    /// <param name="limits">截断说明。</param>
    /// <returns>至多 <see cref="MaxHints"/> 条提示，按重要度排序。</returns>
    private static IReadOnlyList<string> BuildHints(
        IReadOnlyList<KnowledgeGraphNode> nodes,
        IReadOnlyList<KnowledgeGraphEdge> edges,
        KnowledgeGraphLimits limits)
    {
        var hints = new List<string>(5);

        if (nodes.Count == 0)
        {
            hints.Add("这个知识库还没有资料和笔记，图谱是空的。");
            return hints;
        }

        if (limits.IncludedDocuments < limits.TotalDocuments || limits.IncludedNotes < limits.TotalNotes)
        {
            hints.Add(
                $"图上只画了最近的 {limits.IncludedDocuments} / {limits.TotalDocuments} 份资料与 " +
                $"{limits.IncludedNotes} / {limits.TotalNotes} 篇笔记（节点上限 {limits.MaxNodes}）。");
        }

        if (limits.UsedIndexId is null)
            hints.Add("还没有可用的向量索引，因此没有「内容相似」连线；资料入库完成后会自动出现。");
        else if (limits.SimilarityEdgeCount == 0)
            hints.Add($"没有资料的内容相似度超过 {limits.SimilarityThreshold:F2}，所以没有相似连线。");

        // 共现必须自己说明"这不是关系"：两个词总在一起出现，最常见的原因是
        // 它们本来就是同一段话的两半（"PostgreSQL" 与 "pgvector"），也可能是同义反复。
        // 不写这一句，用户会把共现边当成"知识关联"去用。
        // 这条排在低价值提示之前：条数有上限，读图口径的说明不该被"几个专题是空的"挤掉。
        if (limits.CooccurrenceEdgeCount > 0)
            hints.Add($"共现连线只表示两个概念常出现在同一批资料里（当前 {limits.CooccurrenceEdgeCount} 条），不代表它们之间有因果关系。");

        // 实体为空有两种原因：没抽过，或抽了但都被屏蔽/合并且没有资料命中。
        // 分开说清楚，用户才知道下一步该点哪儿。
        if (limits.TotalEntities == 0)
            hints.Add("还没有从资料里抽取概念实体；点「抽取概念」后图上会出现资料里的名词节点。");
        else if (limits.IncludedEntities == 0)
            hints.Add("已抽取的实体都没有落在图上这批资料里，所以没有实体节点（可能被裁掉了）。");
        else if (limits.IncludedEntities < limits.TotalEntities)
            hints.Add($"图上只画了 {limits.IncludedEntities} / {limits.TotalEntities} 个概念实体（实体最多占画布的 1/6）。");

        var degree = new Dictionary<Guid, int>();
        foreach (var edge in edges)
        {
            degree[edge.Source] = degree.GetValueOrDefault(edge.Source) + 1;
            degree[edge.Target] = degree.GetValueOrDefault(edge.Target) + 1;
        }

        var isolatedNotes = nodes.Count(node => node.Kind == GraphNodeKinds.Note && degree.GetValueOrDefault(node.Id) == 0);
        if (isolatedNotes > 0)
            hints.Add($"有 {isolatedNotes} 篇笔记既没有引用资料、也没有归入专题，图上是孤立的点。");

        var emptyTopics = nodes.Count(node => node.Kind == GraphNodeKinds.Topic && degree.GetValueOrDefault(node.Id) == 0);
        if (emptyTopics > 0)
            hints.Add($"有 {emptyTopics} 个专题底下还没有任何资料或笔记。");

        // 条数上限是真实约束，不是"大概不会超"：提示多了用户会当墙纸，
        // 反而连"图上被裁掉了一半资料"这种重要信息都看不见。
        return hints.Count <= MaxHints ? hints : hints.Take(MaxHints).ToList();
    }

    /// <summary>把节点加进列表与索引；重复 ID 直接忽略（同一份数据不可能既是资料又是笔记）。</summary>
    /// <param name="nodes">节点列表。</param>
    /// <param name="nodesById">节点索引。</param>
    /// <param name="node">待加入的节点。</param>
    private static void AddNode(
        List<KnowledgeGraphNode> nodes,
        Dictionary<Guid, KnowledgeGraphNode> nodesById,
        KnowledgeGraphNode node)
    {
        if (nodesById.TryAdd(node.Id, node)) nodes.Add(node);
    }

    /// <summary>取第一句作为副标题：摘要整段塞进节点会溢出，只留第一句。</summary>
    /// <param name="text">摘要文本。</param>
    /// <returns>第一句；空输入返回 null。</returns>
    private static string? FirstSentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        foreach (var separator in new[] { '。', '！', '？', '\n', '.', '!', '?' })
        {
            var index = trimmed.IndexOf(separator);
            if (index > 0) return trimmed[..(index + 1)];
        }

        return trimmed;
    }

    /// <summary>按字符数截断并补省略号；空输入返回 null。</summary>
    /// <param name="text">原文。</param>
    /// <param name="maxLength">最大长度。</param>
    /// <returns>截断后的文本。</returns>
    private static string? Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
    }

    /// <summary>把可能为 null 的列表统一成空列表。</summary>
    /// <typeparam name="T">元素类型。</typeparam>
    /// <param name="values">原始列表。</param>
    /// <returns>非 null 列表。</returns>
    private static IReadOnlyList<T> RawOrEmpty<T>(IReadOnlyList<T>? values) => values ?? [];
}
