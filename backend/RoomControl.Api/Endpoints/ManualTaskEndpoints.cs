using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>手动任务接口：聚合多间教室的控制点为一个总览按钮，支持增删改、排序、立即执行与执行记录查询。</summary>
internal static class ManualTaskEndpoints
{
    /// <summary>注册手动任务相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapManualTaskEndpoints(this IEndpointRouteBuilder api)
    {
        // 手动任务：一个任务聚合多间教室的同名控制点，显示为总览上的一个执行按钮。
        api.MapGet("/manual-tasks", async (ManualTaskService service, CancellationToken cancellationToken) =>
        {
            var tasks = await service.GetAllAsync(cancellationToken);
            return Results.Ok(tasks.Select(EndpointPayloads.ManualTaskPayload));
        });

        // POST /api/manual-tasks：创建手动任务；同一控制点不能重复出现在不同任务中，选项校验失败返回 400/409。
        api.MapPost("/manual-tasks", async (
            ManualTaskDefinitionRequest request,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            var task = await service.CreateAsync(
                request.JoinMappingIds,
                request.Name,
                request.ConfirmBeforeRun,
                cancellationToken);
            return Results.Created($"/api/manual-tasks/{task.Id}", EndpointPayloads.ManualTaskPayload(task));
        }).RequireAuthorization("OperatorOrAdmin");

        // PUT /api/manual-tasks/{taskId}：乐观版本校验后更新任务的目标控制点、名称与二次确认设置。
        api.MapPut("/manual-tasks/{taskId:guid}", async (
            Guid taskId,
            ManualTaskDefinitionRequest request,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            var task = await service.UpdateAsync(
                taskId,
                request.JoinMappingIds,
                request.Name,
                request.ConfirmBeforeRun,
                request.Version,
                cancellationToken);
            return Results.Ok(EndpointPayloads.ManualTaskPayload(task));
        }).RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/manual-tasks/{taskId}?version=...：按可选版本号删除任务，同时清理其执行记录。
        api.MapDelete("/manual-tasks/{taskId:guid}", async (
            Guid taskId,
            int? version,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            await service.DeleteAsync(taskId, version, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // 手动任务页拖拽排序后提交完整顺序，系统总览按钮按此顺序渲染。
        api.MapPut("/manual-tasks/order", async (
            ReorderManualTasksRequest request,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            await service.ReorderAsync(request.TaskIds, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // 点击总览按钮时立即向全部目标教室下发一次脉冲，并逐间返回结果。
        api.MapPost("/manual-tasks/{taskId:guid}/run", async (
            Guid taskId,
            ManualTaskService service,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            // 记录执行人用于审计；未认证名称时使用 anonymous 兜底。
            var actor = context.User.Identity?.Name ?? "anonymous";
            var result = await service.RunAsync(taskId, actor, cancellationToken);
            return Results.Ok(result);
        }).RequireAuthorization("OperatorOrAdmin");

        // 执行摘要只读，保留最近 100 次供手动任务页展开查看。
        api.MapGet("/manual-tasks/{taskId:guid}/executions", async (
            Guid taskId,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            var executions = await service.GetExecutionsAsync(taskId, cancellationToken);
            return Results.Ok(executions);
        });

        return api;
    }
}
