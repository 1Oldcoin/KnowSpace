using System.Text.Json;
using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Contracts;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Endpoints;

/// <summary>
/// 待办端点。
///
/// <para>
/// 待办是<b>全局</b>的（不挂在知识库下）：它是个人日程，按库隔离会把「今天要做什么」切成几份。
/// 全部走 <c>/api</c> 现有的 <c>X-Api-Token</c> 闸门，不新增认证边界。
/// </para>
/// </summary>
public static class TodoEndpoints
{
    /// <summary>注册待办路由。</summary>
    /// <param name="endpoints">端点构建器。</param>
    public static void MapTodoEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/api/todos").WithTags("待办");

        routes.MapGet("", (bool? includeDisabled, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await todos.ListAsync(includeDisabled ?? false, cancellationToken))));

        routes.MapPost("", (CreateTodoRequest request, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await todos.CreateAsync(request.ToCommand(), cancellationToken))));

        routes.MapPost("/{todoId:guid}", (Guid todoId, UpdateTodoRequest request, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await todos.UpdateAsync(todoId, request.ToCommand(), cancellationToken))));

        routes.MapPost("/{todoId:guid}/delete", (Guid todoId, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                await todos.DeleteAsync(todoId, cancellationToken);
                return Results.NoContent();
            }));

        routes.MapPost("/{todoId:guid}/enabled", (Guid todoId, SetTodoEnabledRequest request, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await todos.SetEnabledAsync(todoId, request.Enabled, cancellationToken))));

        routes.MapPost("/{todoId:guid}/complete", (Guid todoId, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await todos.CompleteAsync(todoId, cancellationToken))));

        routes.MapPost("/{todoId:guid}/snooze", (Guid todoId, SnoozeTodoRequest request, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await todos.SnoozeAsync(todoId, request.Minutes, cancellationToken))));

        // AI 自然语言创建（第一步）：只解析，不写库。
        // 拆成两步是因为模型会漏行、算错时间、把一门课拆成两行；
        // 先出草稿让用户确认/修改，再走 /batch 落库，是唯一能容忍模型出错的形状。
        routes.MapPost("/parse", (ParseTodosRequest request, TodoParseService parser, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await parser.ParseAsync(request.Text, cancellationToken))));

        // AI 学习计划（N4）：读学习画像 → 让模型排期 → 出草稿。同样不写库，
        // 用户确认后仍走下面的 /batch，因此幂等语义与自然语言建待办完全一致。
        // 画像为空时返回 409 而不是编一份计划——这是这个功能是否可信的分界线。
        routes.MapPost("/plan", (PlanTodosRequest request, TodoPlanService planner, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                if (request.KnowledgeBaseId is not { } knowledgeBaseId)
                    throw new TodoValidationException("请先选择要参考的知识库。");

                return Results.Ok(await planner.CreatePlanAsync(
                    knowledgeBaseId,
                    request.WindowDays,
                    request.Hint,
                    cancellationToken));
            }));

        // AI 自然语言创建（第二步）：按用户确认后的草稿批量落库。
        // ClientBatchId 由前端在打开对话框时生成一次，重试/连点都复用它 → 天然幂等。
        routes.MapPost("/batch", (CreateTodosBatchRequest request, TodoBatchService batch, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await batch.CreateAsync(request.ToEntries(), request.ClientBatchId, cancellationToken))));

        // 导出。注册在 /{todoId:guid} 之前，避免将来改成 GET 时被当成 ID 匹配。
        routes.MapPost("/export", (ExportTodosRequest? request, TodoService todos, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
            {
                var export = await todos.ExportAsync(
                    request?.Format,
                    request?.IncludeDisabled ?? false,
                    cancellationToken);

                // 文件名含中文：Results.File 会按 RFC 5987 编码 Content-Disposition，
                // 前端已按 filename*=UTF-8'' 解析（见 services/api/todos.ts）。
                return Results.File(export.Content, export.ContentType, export.FileName);
            }));

        // 冷启动补发：桌面壳被系统计划任务拉起、或应用刚从长睡眠中恢复时调用，
        // 把已经到点但没弹过的提醒一次性拿到并立即弹出。
        routes.MapGet("/due", (TodoReminderProcessor processor, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await processor.CatchUpAsync(cancellationToken))));

        // 计划任务注册用：壳层据 NextAt 决定「武装到几点」，据 Count==0 决定删掉任务。
        routes.MapGet("/next-wake", (TodoReminderProcessor processor, CancellationToken cancellationToken) =>
            ApiResults.ExecuteAsync(async () =>
                Results.Ok(await processor.NextWakeSummaryAsync(cancellationToken))));

        // 实时提醒流（SSE）。壳层订阅它来弹右下角通知；不是给浏览器页面用的轮询接口。
        // 刻意不包 ApiResults：这是长连接，一旦开始写响应就不能再按统一错误格式返回。
        routes.MapGet("/events", async (HttpContext context, TodoReminderStream stream) =>
        {
            var cancellationToken = context.RequestAborted;
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            await using var subscription = stream.Subscribe();
            try
            {
                await context.Response.Body.FlushAsync(cancellationToken);
                await foreach (var notice in subscription.Reader.ReadAllAsync(cancellationToken))
                {
                    var json = JsonSerializer.Serialize(notice, TodoEndpointJson.Options);
                    await context.Response.WriteAsync($"data: {json}\n\n", cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // 订阅方断开（关窗、退到托盘、进程被结束）：正常结束，无需记错误。
            }
        }).WithSummary("订阅待办提醒流");
    }
}

/// <summary>提醒流使用的 JSON 设置：与 Minimal API 默认一致（camelCase），便于壳层按同一套名字解析。</summary>
internal static class TodoEndpointJson
{
    /// <summary>序列化选项。</summary>
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };
}
