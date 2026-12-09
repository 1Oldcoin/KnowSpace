using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 概念实体（N5）的回归测试。
///
/// <para>
/// 这一层的风险不是"崩"，而是"算错但看着正常"：同一个概念被记成 5 个实体、
/// 删掉的错词下一次抽取又活过来、合并后旧名字又挂到中间节点上、
/// 共现边被当成因果关系用。所以断言集中在**归属、计数与拒绝路径**。
/// </para>
///
/// <para>
/// 全部是纯领域逻辑，不需要数据库与模型，因此可以逐条钉住"模型胡说了什么"。
/// </para>
/// </summary>
public sealed class KnowledgeEntityTests
{
    /// <summary>固定"现在"，避免断言随运行时间漂移。</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 10, 0, 0, TimeSpan.FromHours(8));

    private static readonly Guid KnowledgeBaseId = Guid.Parse("77777777-0000-0000-0000-000000000001");

    private static readonly Guid EntityA = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    private static readonly Guid EntityB = Guid.Parse("a0000000-0000-0000-0000-00000000000b");
    private static readonly Guid EntityC = Guid.Parse("a0000000-0000-0000-0000-00000000000c");

    private static readonly Guid Doc1 = Guid.Parse("d0000001-0000-0000-0000-000000000001");
    private static readonly Guid Doc2 = Guid.Parse("d0000002-0000-0000-0000-000000000002");

    // ---------- 名字归一化 ----------

    [Fact]
    public void Normalize_strips_surrounding_punctuation_and_collapses_whitespace()
    {
        // 模型很爱写「《C#   进阶》」这种带书名号和双空格的写法。
        Assert.Equal("c# 进阶", EntityNames.Normalize("  《C#   进阶》  "));
    }

    [Fact]
    public void Normalize_lowercases_latin_but_leaves_chinese_alone()
    {
        Assert.Equal("pgvector", EntityNames.Normalize("PGVector"));
        Assert.Equal("向量检索", EntityNames.Normalize("向量检索"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("书")]
    [InlineData("2024")]
    [InlineData("---")]
    public void Normalize_rejects_anything_that_is_not_a_concept(string? name)
    {
        // 单字是切词噪音，纯数字与纯符号不是概念。宁可漏一个，也不要塞满"的、了、2024"。
        Assert.Null(EntityNames.Normalize(name));
    }

    [Fact]
    public void Normalize_rejects_a_name_that_is_really_a_whole_sentence()
    {
        Assert.Null(EntityNames.Normalize(new string('a', EntityLimits.MaxNameLength + 1)));
    }

    [Fact]
    public void Display_name_keeps_the_original_spelling_so_the_ui_does_not_look_shouted_down()
    {
        Assert.Equal("PostgreSQL", EntityNames.ToDisplayName(" PostgreSQL "));
    }

    [Fact]
    public void Snippet_is_collapsed_to_one_line_and_truncated_on_character_boundaries()
    {
        Assert.Equal("第一行 第二行", EntityNames.TruncateSnippet("第一行\r\n第二行"));

        var truncated = EntityNames.TruncateSnippet(new string('字', EntityLimits.MaxSnippetLength + 5));
        Assert.NotNull(truncated);
        Assert.EndsWith("…", truncated);
        Assert.Equal(EntityLimits.MaxSnippetLength + 1, truncated.Length);
    }

    // ---------- 名字归属（保留合并链与屏蔽） ----------

    [Fact]
    public void An_unknown_name_is_reported_as_new()
    {
        var directory = new EntityDirectory([Entity(EntityA, "PostgreSQL")]);

        var resolution = directory.Resolve("mysql");

        Assert.Equal(EntityResolutionKind.New, resolution.Kind);
        Assert.Null(resolution.ResolvedId);
    }

    [Fact]
    public void An_existing_name_resolves_to_its_entity()
    {
        var directory = new EntityDirectory([Entity(EntityA, "PostgreSQL")]);

        Assert.Equal(EntityA, directory.Resolve("postgresql").ResolvedId);
    }

    [Fact]
    public void An_alias_resolves_to_the_entity_that_owns_it()
    {
        var directory = new EntityDirectory([Entity(EntityA, "PostgreSQL", aliases: ["PG"])]);

        Assert.Equal(EntityA, directory.Resolve("pg").ResolvedId);
    }

    [Fact]
    public void A_merged_name_follows_the_chain_to_the_final_entity()
    {
        // A 并进 B、B 又并进 C：只走一跳的话，下次抽取会把 A 挂到已经 Merged 的 B 上，
        // 于是图上多出一个谁都不认识的"幽灵实体"。
        var directory = new EntityDirectory([
            Entity(EntityA, "Postgres", status: EntityStatuses.Merged, mergedInto: EntityB),
            Entity(EntityB, "PostgreSQL", status: EntityStatuses.Merged, mergedInto: EntityC),
            Entity(EntityC, "PgSQL"),
        ]);

        var resolution = directory.Resolve("postgres");

        Assert.Equal(EntityResolutionKind.Existing, resolution.Kind);
        Assert.Equal(EntityC, resolution.ResolvedId);
    }

    [Fact]
    public void A_blocked_entity_is_refused_instead_of_recreated()
    {
        // 删除 = 屏蔽。硬删会让用户在下次抽取时看到"删了又回来了"。
        var directory = new EntityDirectory([Entity(EntityA, "我们", status: EntityStatuses.Blocked)]);

        Assert.Equal(EntityResolutionKind.Blocked, directory.Resolve("我们").Kind);
    }

    [Fact]
    public void A_name_merged_into_a_blocked_entity_is_refused_too()
    {
        var directory = new EntityDirectory([
            Entity(EntityA, "the", status: EntityStatuses.Merged, mergedInto: EntityB),
            Entity(EntityB, "我们", status: EntityStatuses.Blocked),
        ]);

        Assert.Equal(EntityResolutionKind.Blocked, directory.Resolve("the").Kind);
    }

    [Fact]
    public void A_merge_cycle_is_refused_instead_of_looping_forever()
    {
        var directory = new EntityDirectory([
            Entity(EntityA, "甲方", status: EntityStatuses.Merged, mergedInto: EntityB),
            Entity(EntityB, "乙方", status: EntityStatuses.Merged, mergedInto: EntityA),
        ]);

        Assert.Equal(EntityResolutionKind.Blocked, directory.Resolve("甲方").Kind);
    }

    [Fact]
    public void Collect_names_keeps_every_spelling_so_a_merge_does_not_lose_the_alias()
    {
        var directory = new EntityDirectory([Entity(EntityA, "PostgreSQL", aliases: ["PG", "Postgres"])]);

        var names = directory.CollectNames(EntityA);

        Assert.Contains("postgresql", names);
        Assert.Contains("pg", names);
        Assert.Contains("PostgreSQL", names);
    }

    // ---------- 模型输出解析 ----------

    [Fact]
    public void Parser_survives_a_markdown_fence()
    {
        var candidates = EntityExtractionParser.Parse("""
            ```json
            [{"name":"pgvector","kind":"technology"}]
            ```
            """);

        var candidate = Assert.Single(candidates);
        Assert.Equal("pgvector", candidate.Name);
        Assert.Equal(EntityKinds.Technology, EntityKinds.Normalize(candidate.Kind));
    }

    [Fact]
    public void Parser_accepts_a_bare_array_and_a_wrapped_object()
    {
        Assert.Single(EntityExtractionParser.Parse("""[{"name":"向量检索"}]"""));
        Assert.Single(EntityExtractionParser.Parse("""{"entities":[{"name":"向量检索"}]}"""));
    }

    [Fact]
    public void Parser_does_not_care_about_key_casing()
    {
        var candidate = Assert.Single(EntityExtractionParser.Parse("""[{"Name":"向量检索","Type":"concept"}]"""));

        Assert.Equal("向量检索", candidate.Name);
        Assert.Equal("concept", candidate.Kind);
    }

    [Fact]
    public void Parser_accepts_aliases_given_as_a_single_delimited_string()
    {
        var candidate = Assert.Single(
            EntityExtractionParser.Parse("""[{"name":"PostgreSQL","aliases":"PG、Postgres"}]"""));

        Assert.Contains("PG", candidate.Aliases);
        Assert.Contains("Postgres", candidate.Aliases);
    }

    [Fact]
    public void Parser_drops_junk_entries_but_keeps_the_good_ones()
    {
        var candidates = EntityExtractionParser.Parse("""
            [{"name":""},{"name":"2024"},{"name":"a"},{"name":"claude-code","kind":"tool"}]
            """);

        var candidate = Assert.Single(candidates);
        Assert.Equal("claude-code", candidate.Name);
        Assert.Equal(EntityKinds.Technology, EntityKinds.Normalize(candidate.Kind));
    }

    [Fact]
    public void Parser_merges_two_spellings_of_the_same_name_into_one_candidate()
    {
        var candidates = EntityExtractionParser.Parse("""
            [{"name":"PostgreSQL","aliases":["PG"]},{"name":"postgresql","aliases":"Postgres"}]
            """);

        var candidate = Assert.Single(candidates);
        Assert.Contains("PG", candidate.Aliases);
        Assert.Contains("Postgres", candidate.Aliases);
    }

    [Fact]
    public void Parser_returns_nothing_instead_of_throwing_when_the_model_answers_prose()
    {
        Assert.Empty(EntityExtractionParser.Parse("抱歉，我无法完成这个请求。"));
        Assert.Empty(EntityExtractionParser.Parse(null));
    }

    // ---------- 提及聚合 ----------

    [Fact]
    public void The_same_concept_in_three_chunks_is_one_hit_with_three_mentions()
    {
        var aggregation = EntityMentionAggregator.Aggregate(
            [
                new ChunkCandidates(0, [Candidate("pgvector")]),
                new ChunkCandidates(1, [Candidate("pgvector")]),
                new ChunkCandidates(2, [Candidate("PGVector")]),
            ],
            EntityDirectory.Empty);

        var hit = Assert.Single(aggregation.Hits);
        Assert.Equal(3, hit.MentionCount);
        Assert.Equal(0, hit.ChunkIndex);
        Assert.Null(hit.EntityId);
    }

    [Fact]
    public void Repeating_a_word_inside_one_chunk_does_not_inflate_its_importance()
    {
        // 同一段里刷 20 次同一个词不代表更重要；只有在多个切片里出现才是这条资料的主线。
        var aggregation = EntityMentionAggregator.Aggregate(
            [new ChunkCandidates(0, [Candidate("pgvector"), Candidate("pgvector"), Candidate("pgvector")])],
            EntityDirectory.Empty);

        Assert.Equal(1, Assert.Single(aggregation.Hits).MentionCount);
    }

    [Fact]
    public void A_hit_on_an_existing_entity_carries_its_id_so_no_duplicate_row_is_created()
    {
        var directory = new EntityDirectory([Entity(EntityA, "pgvector")]);

        var aggregation = EntityMentionAggregator.Aggregate(
            [new ChunkCandidates(0, [Candidate("PGVector")])],
            directory);

        Assert.Equal(EntityA, Assert.Single(aggregation.Hits).EntityId);
    }

    [Fact]
    public void Blocked_names_are_counted_as_skipped_instead_of_disappearing_silently()
    {
        var directory = new EntityDirectory([Entity(EntityA, "我们", status: EntityStatuses.Blocked)]);

        var aggregation = EntityMentionAggregator.Aggregate(
            [new ChunkCandidates(0, [Candidate("我们"), Candidate("pgvector")])],
            directory);

        Assert.Single(aggregation.Hits);
        Assert.Equal(1, aggregation.SkippedBlocked);
    }

    [Fact]
    public void One_document_cannot_produce_more_entities_than_the_limit()
    {
        var candidates = Enumerable.Range(0, EntityLimits.MaxEntitiesPerDocument + 5)
            .Select(index => Candidate($"concept{index}"))
            .ToList();

        var aggregation = EntityMentionAggregator.Aggregate(
            [new ChunkCandidates(0, candidates)],
            EntityDirectory.Empty);

        Assert.Equal(EntityLimits.MaxEntitiesPerDocument, aggregation.Hits.Count);
        Assert.Equal(5, aggregation.SkippedLimit);
    }

    // ---------- 图谱里的实体 ----------

    [Fact]
    public void An_entity_only_shows_up_when_one_of_its_documents_is_on_the_canvas()
    {
        // 只出现在被裁掉的资料里的实体：画出来就是悬空节点。
        var raw = Raw([Document(Doc1, "a.md")], [], []) with
        {
            Entities = [GraphEntityOf(EntityA, "pgvector", [Doc2])],
            TotalEntities = 1,
        };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.DoesNotContain(graph.Nodes, node => node.Id == EntityA);
        Assert.Equal(0, graph.Limits.IncludedEntities);
        Assert.Contains(graph.Hints, hint => hint.Contains("没有落在这批资料里") || hint.Contains("没有落在图上这批资料里"));
    }

    [Fact]
    public void An_entity_is_wired_to_the_documents_it_was_mentioned_in()
    {
        var raw = Raw([Document(Doc1, "a.md")], [], []) with
        {
            Entities = [GraphEntityOf(EntityA, "pgvector", [Doc1])],
            TotalEntities = 1,
        };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.Contains(graph.Nodes, node => node.Id == EntityA && node.Kind == GraphNodeKinds.Entity);
        Assert.Contains(
            graph.Edges,
            edge => edge.Source == EntityA && edge.Target == Doc1 && edge.Kind == GraphEdgeKinds.Mention);
    }

    [Fact]
    public void Cooccurrence_weight_is_a_document_level_cosine_so_it_stays_between_zero_and_one()
    {
        var raw = Raw([Document(Doc1, "a.md"), Document(Doc2, "b.md")], [], []) with
        {
            Entities =
            [
                GraphEntityOf(EntityA, "pgvector", [Doc1, Doc2]),
                GraphEntityOf(EntityB, "PostgreSQL", [Doc1, Doc2]),
            ],
            TotalEntities = 2,
            Cooccurrences = [new EntityCooccurrence(EntityA, EntityB, 1)],
        };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        var edge = Assert.Single(graph.Edges.Where(item => item.Kind == GraphEdgeKinds.Cooccurrence).ToList());
        // 1 / sqrt(2 × 2) = 0.5
        Assert.Equal(0.5, edge.Weight, 4);
        Assert.InRange(edge.Weight, 0, 1);
    }

    [Fact]
    public void A_cooccurrence_pair_with_an_unknown_end_point_is_dropped_instead_of_left_dangling()
    {
        var raw = Raw([Document(Doc1, "a.md")], [], []) with
        {
            Entities = [GraphEntityOf(EntityA, "pgvector", [Doc1])],
            TotalEntities = 1,
            Cooccurrences = [new EntityCooccurrence(EntityA, Guid.NewGuid(), 1)],
        };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.DoesNotContain(graph.Edges, edge => edge.Kind == GraphEdgeKinds.Cooccurrence);
    }

    [Fact]
    public void One_entity_does_not_become_a_hub_that_touches_everything()
    {
        // 5 个实体全在同一份资料里：如果不限制邻居数，E0 会与另外 4 个全连上，图变毛线球。
        var entities = Enumerable.Range(0, 5)
            .Select(index => GraphEntityOf(Guid.NewGuid(), $"concept{index}", [Doc1]))
            .ToList();

        var hub = entities[0].Id;
        var cooccurrences = entities.Skip(1)
            .Select(entity => new EntityCooccurrence(hub, entity.Id, 1))
            .ToList();

        var raw = Raw([Document(Doc1, "a.md")], [], []) with
        {
            Entities = entities,
            TotalEntities = entities.Count,
            Cooccurrences = cooccurrences,
        };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        var cooccurrenceEdges = graph.Edges.Where(edge => edge.Kind == GraphEdgeKinds.Cooccurrence).ToList();
        Assert.Equal(EntityLimits.MaxCooccurrenceNeighbors, cooccurrenceEdges.Count);
        Assert.Equal(
            EntityLimits.MaxCooccurrenceNeighbors,
            cooccurrenceEdges.Count(edge => edge.Source == hub || edge.Target == hub));
    }

    [Fact]
    public void Cooccurrence_edges_come_with_a_warning_that_they_are_not_causal()
    {
        // 这一句不写，用户会把"两个词常一起出现"当成"知识关联"去用。
        var raw = Raw([Document(Doc1, "a.md")], [], []) with
        {
            Entities =
            [
                GraphEntityOf(EntityA, "pgvector", [Doc1]),
                GraphEntityOf(EntityB, "PostgreSQL", [Doc1]),
            ],
            TotalEntities = 2,
            Cooccurrences = [new EntityCooccurrence(EntityA, EntityB, 1)],
        };

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.Contains(graph.Hints, hint => hint.Contains("不代表它们之间有因果关系"));
    }

    [Fact]
    public void An_empty_entity_layer_explains_how_to_get_one_instead_of_looking_broken()
    {
        var raw = Raw([Document(Doc1, "a.md")], [], []);

        var graph = GraphBuilder.Build(KnowledgeBaseId, raw, null, Now);

        Assert.Equal(0, graph.Limits.TotalEntities);
        Assert.Contains(graph.Hints, hint => hint.Contains("抽取概念"));
    }

    // ---------- 构造辅助 ----------

    private static KnowledgeEntity Entity(
        Guid id,
        string name,
        string status = EntityStatuses.Active,
        Guid? mergedInto = null,
        IReadOnlyList<string>? aliases = null) => new(
        id,
        KnowledgeBaseId,
        name,
        EntityNames.Normalize(name)!,
        EntityKinds.Concept,
        status,
        mergedInto,
        MentionCount: 1,
        DocumentCount: 1,
        Aliases: aliases ?? [],
        CreatedAt: Now.AddHours(-1),
        UpdatedAt: Now.AddHours(-1));

    private static EntityCandidate Candidate(string name, string? kind = EntityKinds.Concept) =>
        new(name, kind, [], null);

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

    private static GraphEntity GraphEntityOf(Guid id, string name, IReadOnlyList<Guid> documentIds) => new(
        id,
        name,
        EntityKinds.Concept,
        MentionCount: documentIds.Count,
        DocumentCount: documentIds.Count,
        DocumentIds: documentIds);
}
