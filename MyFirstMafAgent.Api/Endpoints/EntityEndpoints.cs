using MyFirstMafAgent.Api.Application.Common;
using MyFirstMafAgent.Api.Application.Knowledge;
using MyFirstMafAgent.Api.Contracts;
using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Endpoints;

/// <summary>
/// 概念实体端点（N5）。
///
/// <para>
/// 这套接口的全部意义是<b>让用户能纠正模型</b>：抽错了改名、同一个概念两种写法合并、
/// 纯粹是噪音的直接屏蔽。没有这套纠错，N5 只会在"看起来有点意思"和"全是垃圾"之间随机。
/// </para>
///
/// <para>
/// 挂在知识库下：实体是某个知识库里的概念（同一份资料放两个库会得到两套实体），
/// 合并/改名也随之按库隔离。只有"按 ID 操作单个实体"的路由挂在 <c>/api/entities</c> 下。
/// </para>
/// </summary>
public static class EntityEndpoints
{
    /// <summary>注册实体路由。</summary>
    /// <param name="endpoints">端点构建器。</param>
    public static void MapEntityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api");
        var knowledgeBaseRoutes = api.MapGroup("/knowledge-bases/{knowledgeBaseId:guid}").WithTags("概念实体");
        var entityRoutes = api.MapGroup("/entities").WithTags("概念实体");

        // 列表。默认只返回正常状态；带上 includeInactive 才能看到"已合并/已屏蔽"的。
        //
        // 注意：这里的外层 lambda 不能写 async。`async (…) => ApiResults.ExecuteAsync(…)`
        // 会让处理器变成 Task<Task<IResult>>，Minimal API 只 await 一层，第二层的 Task
        // 会被当成响应体拿去 JSON 序列化，结果是 500 + 一段"无法序列化异步状态机"的怪错误。
        knowledgeBaseRoutes.MapGet("/entities", (
            Guid knowledgeBaseId,
            bool? includeInactive,
            EntityService entities,
            CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                var list = await entities.ListAsync(knowledgeBaseId, includeInactive ?? false, cancellationToken);
                return list is null
                    ? Results.NotFound(new { error = "知识库不存在。" })
                    : Results.Ok(list);
            }));

        // 排抽取任务。返回的是"排了几个"，不是"抽了几个"——抽取在任务中心里慢慢跑。
        knowledgeBaseRoutes.MapPost("/entities/extract", (
            Guid knowledgeBaseId,
            bool? force,
            EntityService entities,
            CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                var result = await entities.QueueExtractionAsync(knowledgeBaseId, force ?? false, cancellationToken);
                return result is null
                    ? Results.NotFound(new { error = "知识库不存在。" })
                    : Results.Ok(result);
            }));

        // 改名。旧名字自动降级成别名——否则下次抽取会把旧名字当新实体重新建出来。
        entityRoutes.MapPost("/{entityId:guid}/rename", (
            Guid entityId,
            RenameEntityRequest request,
            EntityService entities,
            CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                var result = await entities.RenameAsync(entityId, request.Name, cancellationToken);
                if (!result.Merged) return Results.Conflict(new { error = result.Error });
                return Results.Ok(result.Target);
            }));

        // 加别名。别名与别的实体重名会被拒绝（409 二义）。
        entityRoutes.MapPost("/{entityId:guid}/aliases", (
            Guid entityId,
            AddEntityAliasesRequest request,
            EntityService entities,
            CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                var result = await entities.AddAliasesAsync(entityId, request.Aliases, cancellationToken);
                if (!result.Merged) return Results.Conflict(new { error = result.Error });
                return Results.Ok(result.Target);
            }));

        // 合并：把 source 合进 target。合并后 source 变成"路标"，不再显示，但名字仍占位。
        entityRoutes.MapPost("/{entityId:guid}/merge", (
            Guid entityId,
            MergeEntityRequest request,
            EntityService entities,
            CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                if (request.SourceId is not { } sourceId)
                    throw new EntityValidationException("请提供要合并进来的实体 ID。");

                var result = await entities.MergeAsync(entityId, sourceId, cancellationToken);
                if (!result.Merged) return Results.Conflict(new { error = result.Error });
                return Results.Ok(result.Target);
            }));

        // 屏蔽 / 取消屏蔽。"删除"就是屏蔽：保留名字占位，避免下次抽取复活。
        entityRoutes.MapPost("/{entityId:guid}/blocked", (
            Guid entityId,
            SetEntityBlockedRequest request,
            EntityService entities,
            CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                var entity = await entities.SetBlockedAsync(entityId, request.Blocked, cancellationToken);
                return entity is null
                    ? Results.Conflict(new { error = "实体不存在，或已被合并（已合并的实体不能直接屏蔽/还原）。" })
                    : Results.Ok(entity);
            }));
    }
}

/// <summary>
/// 实体操作的参数校验失败。单独一个类型而不是复用 <see cref="TodoValidationException"/>：
/// 后者属于待办领域，混用会让"哪个领域的错"变得含糊。
/// </summary>
public sealed class EntityValidationException(string message) : Exception(message);
