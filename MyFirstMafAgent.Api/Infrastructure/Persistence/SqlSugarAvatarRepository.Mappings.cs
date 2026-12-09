using System.Text.Json;
using MyFirstMafAgent.Api.Domain.Avatar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 分身仓储的映射分部：领域对象与 <c>*SchemaEntity</c> 行对象的双向转换，以及 JSON 列的序列化。
///
/// <para>
/// 映射集中在单独文件里，是因为它数量多（每个聚合各一对）、改动少但被所有分部依赖。
/// 只依赖 <see cref="JsonOptions"/> 与 <c>System.Text.Json</c>，不碰数据库，便于单独审查。
/// </para>
/// </summary>
public sealed partial class SqlSugarAvatarRepository
{
    private static AvatarIngestion ToDomain(AvatarIngestionSchemaEntity entity) =>
        AvatarIngestion.Restore(
            entity.Id,
            entity.SourceType,
            entity.SourceRef,
            entity.IdempotencyKey,
            Deserialize<Guid>(entity.FragmentIds),
            Deserialize<Guid>(entity.SupersedesIds),
            entity.Status,
            entity.Stage,
            entity.Error,
            entity.MemoryCount,
            entity.InsightCount,
            entity.StatsJson,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.StartedAt,
            entity.CompletedAt);

    private static AvatarIngestionSchemaEntity ToEntity(AvatarIngestion ingestion) => new()
    {
        Id = ingestion.Id,
        SourceType = ingestion.SourceType,
        SourceRef = ingestion.SourceRef,
        IdempotencyKey = ingestion.IdempotencyKey,
        FragmentIds = Serialize(ingestion.FragmentIds),
        SupersedesIds = Serialize(ingestion.SupersedesMemoryIds),
        Status = ingestion.Status,
        Stage = ingestion.Stage,
        Error = ingestion.Error,
        MemoryCount = ingestion.MemoryCount,
        InsightCount = ingestion.InsightCount,
        StatsJson = ingestion.StatsJson,
        CreatedAt = ingestion.CreatedAt,
        UpdatedAt = ingestion.UpdatedAt,
        StartedAt = ingestion.StartedAt,
        CompletedAt = ingestion.CompletedAt
    };

    private static AvatarInsightVersion ToDomain(AvatarInsightVersionSchemaEntity entity) =>
        AvatarInsightVersion.Restore(
            entity.Id,
            entity.InsightId,
            entity.Dimension,
            entity.Title,
            entity.Content,
            entity.Confidence,
            entity.Status,
            entity.Scope,
            Deserialize<Guid>(entity.EvidenceIds),
            entity.SupersedesId,
            entity.CreatedAt,
            entity.UpdatedAt);

    private static AvatarEntity ToDomain(AvatarEntitySchemaEntity entity) =>
        AvatarEntity.Restore(
            entity.Id,
            entity.EntityType,
            entity.Name,
            Deserialize<string>(entity.Aliases),
            entity.MetadataJson,
            entity.CreatedAt,
            entity.UpdatedAt);

    private static AvatarEntitySchemaEntity ToEntity(AvatarEntity entity) => new()
    {
        Id = entity.Id,
        EntityType = entity.EntityType,
        Name = entity.Name,
        Aliases = Serialize(entity.Aliases),
        MetadataJson = entity.MetadataJson,
        CreatedAt = entity.CreatedAt,
        UpdatedAt = entity.UpdatedAt
    };

    private static AvatarEvalCase ToDomain(AvatarEvalCaseSchemaEntity entity) =>
        AvatarEvalCase.Restore(
            entity.Id,
            entity.Category,
            entity.Question,
            entity.ExpectedAnswer,
            Deserialize<Guid>(entity.MustMemoryIds),
            Deserialize<Guid>(entity.ForbiddenMemoryIds),
            Deserialize<string>(entity.Rubric),
            entity.Split,
            entity.Active,
            entity.CreatedAt,
            entity.UpdatedAt);

    private static AvatarEvalRun ToDomain(AvatarEvalRunSchemaEntity entity) =>
        AvatarEvalRun.Restore(
            entity.Id,
            entity.Status,
            entity.Total,
            entity.Passed,
            entity.FactErrorCount,
            entity.CitationAccuracy,
            entity.StyleScore,
            entity.Summary,
            entity.StartedAt,
            entity.CompletedAt);

    private static AvatarProfile ToDomain(AvatarProfileSchemaEntity entity) =>
        AvatarProfile.Restore(
            entity.Id,
            entity.DisplayName,
            entity.Headline,
            entity.Personality,
            entity.Values,
            entity.Strengths,
            entity.Weaknesses,
            entity.Skills,
            entity.Resources,
            entity.Constraints,
            entity.LongTermGoals,
            entity.RiskPreference,
            entity.CreatedAt,
            entity.UpdatedAt);

    private static AvatarProfileSchemaEntity ToEntity(AvatarProfile profile) => new()
    {
        Id = profile.Id,
        DisplayName = profile.DisplayName,
        Headline = profile.Headline,
        Personality = profile.Personality,
        Values = profile.Values,
        Strengths = profile.Strengths,
        Weaknesses = profile.Weaknesses,
        Skills = profile.Skills,
        Resources = profile.Resources,
        Constraints = profile.Constraints,
        LongTermGoals = profile.LongTermGoals,
        RiskPreference = profile.RiskPreference,
        CreatedAt = profile.CreatedAt,
        UpdatedAt = profile.UpdatedAt
    };

    private static AvatarExperience ToDomain(AvatarExperienceSchemaEntity entity) =>        AvatarExperience.Restore(
            entity.Id,
            entity.OccurredAt,
            entity.Category,
            entity.Title,
            entity.Content,
            entity.Outcome,
            entity.Emotion,
            entity.Impact,
            Deserialize<string>(entity.Tags),
            entity.CreatedAt);

    private static AvatarExperienceSchemaEntity ToEntity(AvatarExperience experience) => new()
    {
        Id = experience.Id,
        OccurredAt = experience.OccurredAt,
        Category = experience.Category,
        Title = experience.Title,
        Content = experience.Content,
        Outcome = experience.Outcome,
        Emotion = experience.Emotion,
        Impact = experience.Impact,
        Tags = Serialize(experience.Tags),
        CreatedAt = experience.CreatedAt
    };

    private static AvatarFragment ToDomain(AvatarFragmentSchemaEntity entity) =>
        AvatarFragment.Restore(
            entity.Id,
            entity.Kind,
            entity.Title,
            entity.Content,
            entity.OccurredAt,
            entity.Source,
            Deserialize<string>(entity.Tags),
            entity.IsDigested,
            entity.CreatedAt);

    private static AvatarFragmentSchemaEntity ToEntity(AvatarFragment fragment) => new()
    {
        Id = fragment.Id,
        Kind = fragment.Kind,
        Title = fragment.Title,
        Content = fragment.Content,
        OccurredAt = fragment.OccurredAt,
        Source = fragment.Source,
        Tags = Serialize(fragment.Tags),
        IsDigested = fragment.IsDigested,
        CreatedAt = fragment.CreatedAt
    };

    private static AvatarMemory ToDomain(AvatarMemorySchemaEntity entity) =>
        AvatarMemory.RestoreV2(
            entity.Id,
            entity.FragmentId,
            entity.Kind,
            entity.Title,
            entity.Summary,
            entity.Content,
            entity.OccurredAt,
            Deserialize<string>(entity.People),
            Deserialize<string>(entity.Tags),
            entity.Emotion,
            entity.Importance,
            entity.Source,
            entity.VectorState,
            entity.CreatedAt,
            entity.UpdatedAt,
            entity.MemoryType,
            entity.Stability,
            entity.Confidence,
            entity.LifecycleStatus,
            entity.ValidFrom,
            entity.ValidTo,
            entity.SupersedesId,
            entity.StructuredData,
            entity.PrivacyLevel,
            entity.LastConfirmedAt,
            entity.LastUsedAt,
            entity.EvidenceCount);

    private static AvatarMemorySchemaEntity ToEntity(AvatarMemory memory) => new()
    {
        Id = memory.Id,
        FragmentId = memory.FragmentId,
        Kind = memory.Kind,
        Title = memory.Title,
        Summary = memory.Summary,
        Content = memory.Content,
        OccurredAt = memory.OccurredAt,
        People = Serialize(memory.People),
        Tags = Serialize(memory.Tags),
        Emotion = memory.Emotion,
        Importance = memory.Importance,
        Source = memory.Source,
        VectorState = memory.VectorState,
        MemoryType = memory.MemoryType,
        Stability = memory.Stability,
        Confidence = memory.Confidence,
        LifecycleStatus = memory.LifecycleStatus,
        ValidFrom = memory.ValidFrom,
        ValidTo = memory.ValidTo,
        SupersedesId = memory.SupersedesId,
        StructuredData = memory.StructuredData,
        PrivacyLevel = memory.PrivacyLevel,
        LastConfirmedAt = memory.LastConfirmedAt,
        LastUsedAt = memory.LastUsedAt,
        EvidenceCount = memory.EvidenceCount,
        CreatedAt = memory.CreatedAt,
        UpdatedAt = memory.UpdatedAt
    };

    private static AvatarInsight ToDomain(AvatarInsightSchemaEntity entity) =>
        AvatarInsight.Restore(
            entity.Id,
            entity.Dimension,
            entity.Title,
            entity.Content,
            entity.Confidence,
            entity.EvidenceCount,
            Deserialize<string>(entity.Evidence),
            entity.UpdatedAt);

    private static AvatarInsightSchemaEntity ToEntity(AvatarInsight insight) => new()
    {
        Id = insight.Id,
        Dimension = insight.Dimension,
        Title = insight.Title,
        Content = insight.Content,
        Confidence = insight.Confidence,
        EvidenceCount = insight.EvidenceCount,
        Evidence = Serialize(insight.Evidence),
        UpdatedAt = insight.UpdatedAt
    };

    private static AvatarBehavior ToDomain(AvatarBehaviorSchemaEntity entity) =>
        AvatarBehavior.Restore(
            entity.Id,
            entity.OccurredOn,
            entity.Category,
            entity.Description,
            entity.DurationMinutes,
            entity.Mood,
            Deserialize<string>(entity.Tags),
            entity.Source,
            entity.CreatedAt);

    private static AvatarBehaviorSchemaEntity ToEntity(AvatarBehavior behavior) => new()
    {
        Id = behavior.Id,
        OccurredOn = behavior.OccurredOn,
        Category = behavior.Category,
        Description = behavior.Description,
        DurationMinutes = behavior.DurationMinutes,
        Mood = behavior.Mood,
        Tags = Serialize(behavior.Tags),
        Source = behavior.Source,
        CreatedAt = behavior.CreatedAt
    };

    private static AvatarRelationship ToDomain(AvatarRelationshipSchemaEntity entity) =>
        AvatarRelationship.Restore(
            entity.Id,
            entity.Name,
            entity.Role,
            entity.Closeness,
            entity.Influence,
            entity.Notes,
            entity.CreatedAt,
            entity.UpdatedAt);

    private static AvatarRelationshipSchemaEntity ToEntity(AvatarRelationship relationship) => new()
    {
        Id = relationship.Id,
        Name = relationship.Name,
        Role = relationship.Role,
        Closeness = relationship.Closeness,
        Influence = relationship.Influence,
        Notes = relationship.Notes,
        CreatedAt = relationship.CreatedAt,
        UpdatedAt = relationship.UpdatedAt
    };

    private static AvatarSimulation ToDomain(AvatarSimulationSchemaEntity entity) =>
        AvatarSimulation.Restore(
            entity.Id,
            entity.Scenario,
            entity.Goal,
            entity.HorizonMonths,
            entity.Status,
            entity.SuccessProbability,
            entity.Confidence,
            entity.Summary,
            entity.Report,
            Deserialize<AvatarKeyFactor>(entity.KeyFactors),
            Deserialize<AvatarMilestone>(entity.Milestones),
            Deserialize<AvatarRisk>(entity.Risks),
            Deserialize<string>(entity.NextActions),
            entity.Model,
            entity.ErrorMessage,
            entity.CreatedAt,
            entity.CompletedAt);

    private static AvatarSimulationSchemaEntity ToEntity(AvatarSimulation simulation) => new()
    {
        Id = simulation.Id,
        Scenario = simulation.Scenario,
        Goal = simulation.Goal,
        HorizonMonths = simulation.HorizonMonths,
        Status = simulation.Status,
        SuccessProbability = simulation.SuccessProbability,
        Confidence = simulation.Confidence,
        Summary = simulation.Summary,
        Report = simulation.Report,
        KeyFactors = Serialize(simulation.KeyFactors),
        Milestones = Serialize(simulation.Milestones),
        Risks = Serialize(simulation.Risks),
        NextActions = Serialize(simulation.NextActions),
        Model = simulation.Model,
        ErrorMessage = simulation.ErrorMessage,
        CreatedAt = simulation.CreatedAt,
        CompletedAt = simulation.CompletedAt
    };

    /// <summary>把字符串集合写成 JSON 数组文本；保持 <see cref="JsonOptions"/> 的 camelCase 约定。</summary>
    /// <param name="values">要序列化的集合。</param>
    private static string Serialize<T>(IReadOnlyList<T> values) =>
        JsonSerializer.Serialize(values, JsonOptions);

    /// <summary>
    /// 读取 JSON 数组列。历史数据里可能有空值或非法 JSON，
    /// 这两种情况都返回空集合而不是抛异常，避免一条脏数据让整个列表接口 500。
    /// </summary>
    /// <param name="json">数据库里的 JSON 文本。</param>
    private static IReadOnlyList<T> Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
