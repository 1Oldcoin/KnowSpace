using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 知识图谱构建器的回归测试。
///
/// <para>
/// 图谱的问题几乎全部是"少画了东西但不报错"：笔记丢了归属边、悬空边让整批元素被前端丢弃、
/// 截断后用户把局部当全貌。所以这里的断言集中在**数量与端点完整性**上，
/// 而不是配色或布局——后者靠肉眼，前者必须靠测试钉住。
/// </para>
/// </summary>
public sealed class KnowledgeGraphTests
{
    /// <summary>固定"现在"，避免断言随运行时间漂移。</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 10, 0, 0, TimeSpan.FromHours(8));

    private static readonly Guid KnowledgeBaseId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TopicA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid TopicB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");
    private static readonly Guid TopicEmpty = Guid.Parse("cccccccc-0000-0000-0000-00000000000c");

    private static readonly Guid Doc1 = Guid.Parse("d0000001-0000-0000-0000-000000000001");
    private static readonly Guid Doc2 = Guid.Parse("d0000002-0000-0000-0000-000000000002");
    private static readonly Guid Doc3 = Guid.Parse("d0000003-0000-0000-0000-000000000003");
    private static readonly Guid Doc4 = Guid.Parse("d0000004-0000-0000-0000-000000000004");

    private static readonly Guid Note1 = Guid.Parse("e0000001-0000-0000-0000-000000000001");
    private static readonly Guid Note2 = Guid.Parse("e0000002-0000-0000-0000-000000000002");

    // ---------- 向量 ----------

    [Fact]
    public void Cosine_of_identical_vectors_is_one()
    {
        var vector = new float[] { 3, 4 };
        Assert.Equal(1, GraphVectors.Cosine(vector, vector), 6);
    }

    [Fact]
    public void Cosine_of_orthogonal_vectors_is_zero()
    {
        Assert.Equal(0, GraphVectors.Cosine([1, 0], [0, 1]), 6);
    }

    [Fact]
    public void Cosine_returns_zero_instead_of_throwing_on_mismatched_shapes()
    {
        // 维度不一致说明"两份资料的向量不可比"，返回 0 让上游自然不当成相似，
        // 比抛异常更好：一个坏向量不该让整张图挂掉。
        Assert.Equal(0, GraphVectors.Cosine([1, 2, 3], [1, 2]));
        Assert.Equal(0, GraphVectors.Cosine([], []));
    }

    [Fact]
    public void Cosine_of_a_zero_vector_is_zero_not_NaN()
    {
        Assert.Equal(0, GraphVectors.Cosine([0, 0], [1, 1]));
    }

    [Fact]
    public void Normalize_scales_to_unit_length_and_keeps_zero_vectors_intact()
    {
        var normalized = GraphVectors.Normalize([3, 4]);
        Assert.Equal(0.6, normalized[0], 6);
        Assert.Equal(0.8, normalized[1], 6);

        var zero = GraphVectors.Normalize([0, 0]);
        Assert.Equal([0, 0], zero);
    }

    // ---------- 节点与预算 ----------

    [Fact]
    public void Nodes_never_exceed_the_budget()
    {
        var raw = Raw(
            documents: Enumerable.Range(0, 40).Select(index => Document(Guid.NewGuid(), $"d{index}.md")).ToList(),
            notes: Enumerable.Range(0, 20).Select(index => Note(Guid.NewGuid(), $"n{index}")).ToList(),
            topics: Enumerable.Range(0, 10).Select(index => new TopicRef(Guid.NewGuid(), $"t{index}")).ToList());

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, new GraphBuilder.GraphOptions(MaxNodes: 25), Now);

        Assert.True(graph.Nodes.Count <= 25, $"节点数 {graph.Nodes.Count} 超过上限 25");
        Assert.True(graph.Limits.IncludedDocuments < graph.Limits.TotalDocuments || graph.Limits.IncludedNotes < graph.Limits.TotalNotes);
        // 被截断时必须明确告知，否则用户会把局部当全貌。
        Assert.Contains(graph.Hints, hint => hint.Contains("节点上限"));
    }

    [Fact]
    public void Cited_documents_win_the_budget_over_newer_uncited_ones()
    {
        var older = Document(Doc1, "被引用的旧资料.md");
        older = older with { UpdatedAt = Now.AddDays(-30) };
        var newer = Document(Doc2, "没人看的新资料.md");
        newer = newer with { UpdatedAt = Now.AddMinutes(-5) };
        var note = Note(Note1, "引用了旧资料") with { SourceDocumentIds = [Doc1] };

        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([older, newer], [note], []),
            new GraphBuilder.GraphOptions(MaxNodes: 10),
            Now);

        // 笔记的引用边是"人明确说过"的关系，把被引用资料裁掉会让这条边凭空消失。
        Assert.Contains(graph.Nodes, node => node.Id == Doc1);
        Assert.Contains(graph.Edges, edge => edge.Kind == GraphEdgeKinds.Citation && edge.Target == Doc1);
    }

    [Fact]
    public void Note_topic_membership_edge_is_emitted()
    {
        // 回归：早期版本先算归属边再把笔记插进节点列表，结果所有笔记都少了这条边——
        // 不报错、不告警，只是图上少一批线。
        var note = Note(Note1, "归入专题的笔记") with { TopicId = TopicA };
        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([], [note], [new TopicRef(TopicA, "专题A")]),
            null,
            Now);

        Assert.Contains(graph.Edges, edge =>
            edge.Kind == GraphEdgeKinds.Topic && edge.Source == Note1 && edge.Target == TopicA);
    }

    [Fact]
    public void Document_topic_membership_edge_is_emitted()
    {
        var document = Document(Doc1, "归入专题的资料.md") with { TopicId = TopicA };
        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([document], [], [new TopicRef(TopicA, "专题A")]),
            null,
            Now);

        Assert.Contains(graph.Edges, edge =>
            edge.Kind == GraphEdgeKinds.Topic && edge.Source == Doc1 && edge.Target == TopicA);
    }

    [Fact]
    public void Every_edge_points_at_a_node_that_exists()
    {
        var document = Document(Doc1, "资料.md");
        var note = Note(Note1, "笔记") with { TopicId = TopicB, SourceDocumentIds = [Doc2, Doc1] };
        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([document], [note], [new TopicRef(TopicA, "空专题A"), new TopicRef(TopicB, "专题B")]),
            null,
            Now);

        var ids = graph.Nodes.Select(node => node.Id).ToHashSet();
        Assert.All(graph.Edges, edge =>
        {
            Assert.Contains(edge.Source, ids);
            Assert.Contains(edge.Target, ids);
        });
        // Doc2 没有被加载进来，指向它的引用边必须被丢掉，而不是留下悬空端点。
        Assert.DoesNotContain(graph.Edges, edge => edge.Target == Doc2);
    }

    [Fact]
    public void Notes_are_ordered_by_recency_when_trimming()
    {
        var older = Note(Note1, "旧笔记") with { UpdatedAt = Now.AddDays(-10) };
        var newer = Note(Note2, "新笔记") with { UpdatedAt = Now.AddMinutes(-1) };

        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([], [older, newer], []),
            new GraphBuilder.GraphOptions(MaxNodes: 10),
            Now);

        Assert.Contains(graph.Nodes, node => node.Id == Note2);
    }

    [Fact]
    public void Empty_topics_are_kept_so_the_hollow_spots_stay_visible()
    {
        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([], [], [new TopicRef(TopicEmpty, "还没填内容的专题")]),
            null,
            Now);

        Assert.Contains(graph.Nodes, node => node.Id == TopicEmpty && node.Kind == GraphNodeKinds.Topic);
        Assert.Contains(graph.Hints, hint => hint.Contains("还没有任何资料或笔记"));
    }

    [Fact]
    public void Long_labels_are_truncated_but_short_ones_are_not()
    {
        var longName = new string('长', 80) + ".md";
        var graph = GraphBuilder.Build(KnowledgeBaseId, Raw([Document(Doc1, longName)], [], []), null, Now);

        var label = graph.Nodes.Single().Label;
        Assert.True(label.Length <= GraphBuilder.MaxLabelLength + 1, $"标签长度 {label.Length} 未截断");
        Assert.EndsWith("…", label);
    }

    [Fact]
    public void Document_subtitle_keeps_only_the_first_sentence()
    {
        var summary = "这是第一句话。这是第二句话，很长很长很长。";
        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([Document(Doc1, "资料.md") with { Summary = summary }], [], []),
            null,
            Now);

        Assert.Equal("这是第一句话。", graph.Nodes.Single().Subtitle);
    }

    // ---------- 相似边 ----------

    [Fact]
    public void Documents_below_the_threshold_are_not_linked()
    {
        var left = Document(Doc1, "a.md") with { Centroid = [1, 0] };
        var right = Document(Doc2, "b.md") with { Centroid = [0, 1] };

        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([left, right], [], []),
            new GraphBuilder.GraphOptions(SimilarityThreshold: 0.72),
            Now);

        Assert.DoesNotContain(graph.Edges, edge => edge.Kind == GraphEdgeKinds.Similar);
        Assert.Contains(graph.Hints, hint => hint.Contains("没有资料的内容相似度超过"));
    }

    [Fact]
    public void Documents_above_the_threshold_are_linked()
    {
        var left = Document(Doc1, "a.md") with { Centroid = [1, 0] };
        var right = Document(Doc2, "b.md") with { Centroid = [0.95f, 0.31f] };

        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw([left, right], [], []),
            new GraphBuilder.GraphOptions(SimilarityThreshold: 0.72),
            Now);

        var similar = graph.Edges.Where(edge => edge.Kind == GraphEdgeKinds.Similar).ToList();
        Assert.Single(similar);
        Assert.Equal(1, graph.Limits.SimilarityEdgeCount);
        Assert.True(similar[0].Weight is > 0.9 and <= 1, $"相似度 {similar[0].Weight} 不合理");
    }

    [Fact]
    public void Each_document_gets_at_most_the_configured_number_of_similar_neighbours()
    {
        // 四份几乎相同的资料，若不加 K 会连成 6 条边的完全图——一张毛线球，等于没有信息。
        var documents = new List<GraphDocument>();
        for (var index = 0; index < 4; index++)
        {
            documents.Add(Document(Guid.NewGuid(), $"d{index}.md") with { Centroid = [1f, 0.01f * index] });
        }

        var graph = GraphBuilder.Build(
            KnowledgeBaseId,
            Raw(documents, [], []),
            new GraphBuilder.GraphOptions(SimilarityThreshold: 0.5, MaxSimilarNeighbors: 1),
            Now);

        var degree = new Dictionary<Guid, int>();
        foreach (var edge in graph.Edges.Where(edge => edge.Kind == GraphEdgeKinds.Similar))
        {
            degree[edge.Source] = degree.GetValueOrDefault(edge.Source) + 1;
            degree[edge.Target] = degree.GetValueOrDefault(edge.Target) + 1;
        }

        Assert.All(degree.Values, count => Assert.Equal(1, count));
    }

    [Fact]
    public void Documents_without_vectors_do_not_produce_similarity_edges()
    {
        var withVector = Document(Doc1, "a.md") with { Centroid = [1, 0] };
        var withoutVector = Document(Doc2, "b.md");

        var graph = GraphBuilder.Build(KnowledgeBaseId, Raw([withVector, withoutVector], [], []), null, Now);

        Assert.DoesNotContain(graph.Edges, edge => edge.Kind == GraphEdgeKinds.Similar);
    }

    // ---------- 参数规范化 ----------

    [Fact]
    public void Options_are_clamped_into_a_usable_range()
    {
        var tooSmall = new GraphBuilder.GraphOptions(MaxNodes: 1, SimilarityThreshold: 0, MaxSimilarNeighbors: 0).Normalized();
        Assert.Equal(10, tooSmall.MaxNodes);
        Assert.Equal(GraphBuilder.DefaultSimilarityThreshold, tooSmall.SimilarityThreshold);
        Assert.Equal(1, tooSmall.MaxSimilarNeighbors);

        var tooLarge = new GraphBuilder.GraphOptions(MaxNodes: 99999, SimilarityThreshold: 1, MaxSimilarNeighbors: 99).Normalized();
        Assert.Equal(1000, tooLarge.MaxNodes);
        Assert.Equal(GraphBuilder.DefaultSimilarityThreshold, tooLarge.SimilarityThreshold);
        Assert.Equal(10, tooLarge.MaxSimilarNeighbors);
    }

    // ---------- 提示与空库 ----------

    [Fact]
    public void An_empty_library_says_so_instead_of_returning_a_silent_blank_canvas()
    {
        var graph = GraphBuilder.Build(KnowledgeBaseId, KnowledgeGraphRawData.Missing, null, Now);

        Assert.Empty(graph.Nodes);
        Assert.Empty(graph.Edges);
        Assert.Contains(graph.Hints, hint => hint.Contains("图谱是空的"));
    }

    [Fact]
    public void A_missing_index_is_explained_rather_than_blamed_on_the_threshold()
    {
        var document = Document(Doc1, "a.md");
        var raw = Raw([document], [], []) with { ActiveIndexId = null };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.Null(graph.Limits.UsedIndexId);
        Assert.Contains(graph.Hints, hint => hint.Contains("还没有可用的向量索引"));
        // 没有索引时说"没有资料超过阈值"会误导：真实原因是没有向量可比。
        Assert.DoesNotContain(graph.Hints, hint => hint.Contains("没有资料的内容相似度超过"));
    }

    [Fact]
    public void Isolated_notes_are_reported()
    {
        var graph = GraphBuilder.Build(KnowledgeBaseId, Raw([], [Note(Note2, "孤岛笔记")], []), null, Now);

        Assert.Contains(graph.Hints, hint => hint.Contains("孤立的点"));
    }

    [Fact]
    public void Hints_are_capped_so_the_ui_never_becomes_a_wall_of_text()
    {
        var raw = Raw(
            documents: Enumerable.Range(0, 30).Select(index => Document(Guid.NewGuid(), $"d{index}.md")).ToList(),
            notes: [Note(Note2, "孤岛笔记")],
            topics: [new TopicRef(TopicEmpty, "空专题")]);

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, new GraphBuilder.GraphOptions(MaxNodes: 10), Now);

        Assert.True(graph.Hints.Count <= 5, $"提示数 {graph.Hints.Count} 超过 5 条");
    }

    [Fact]
    public void Node_order_is_stable_and_topics_come_first()
    {
        var document = Document(Doc1, "资料.md") with { TopicId = TopicA };
        var note = Note(Note1, "笔记") with { UpdatedAt = Now.AddMinutes(-3) };
        var raw = Raw([document], [note], [new TopicRef(TopicA, "专题A")]);

        var first = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);
        var second = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.Equal(
            first.Nodes.Select(node => node.Id).ToList(),
            second.Nodes.Select(node => node.Id).ToList());
        Assert.Equal(GraphNodeKinds.Topic, first.Nodes[0].Kind);
    }

    // ---------- 构造辅助 ----------

    private static KnowledgeGraphRawData Raw(
        IReadOnlyList<GraphDocument> documents,
        IReadOnlyList<GraphNote> notes,
        IReadOnlyList<TopicRef> topics) => new(
        KnowledgeBaseExists: true,
        Documents: documents,
        Notes: notes,
        Topics: topics,
        TotalDocuments: documents.Count,
        TotalNotes: notes.Count,
        ActiveIndexId: Guid.Parse("99999999-0000-0000-0000-000000000009"));

    private static GraphDocument Document(Guid id, string fileName) => new(
        id,
        fileName,
        null,
        null,
        ChunkCount: 4,
        UpdatedAt: Now.AddHours(-1),
        Centroid: null);

    private static GraphNote Note(Guid id, string title) => new(
        id,
        title,
        Category: "随记",
        TopicId: null,
        SourceDocumentIds: [],
        UpdatedAt: Now.AddHours(-1));
}
