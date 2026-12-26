using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Manual Task Endpoints相关的 HTTP API。</summary>
internal static class ManualTaskEndpoints
{
    /// <summary>注册Manual Task Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapManualTaskEndpoints(this IEndpointRouteBuilder api)
    {
        // 手动任务：一个任务聚合多间教室的同名控制点，显示为总览上的一个执行按钮。
        api.MapGet("/manual-tasks", async (ManualTaskService service, CancellationToken cancellationToken) =>
        {
            // tasks：保存tasks值。
            var tasks = await service.GetAllAsync(cancellationToken);
            return Results.Ok(tasks.Select(EndpointHelpers.ManualTaskPayload));
        });

        api.MapPost("/manual-tasks", async (
            ManualTaskDefinitionRequest request,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            // task：异步操作返回的 当前待执行或正在执行的任务。
            var task = await service.CreateAsync(
                request.JoinMappingIds,
                request.Name,
                request.ConfirmBeforeRun,
                cancellationToken);
            return Results.Created($"/api/manual-tasks/{task.Id}", EndpointHelpers.ManualTaskPayload(task));
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapPut("/manual-tasks/{taskId:guid}", async (
            Guid taskId,
            ManualTaskDefinitionRequest request,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            // task：异步操作返回的 当前待执行或正在执行的任务。
            var task = await service.UpdateAsync(
                taskId,
                request.JoinMappingIds,
                request.Name,
                request.ConfirmBeforeRun,
                request.Version,
                cancellationToken);
            return Results.Ok(EndpointHelpers.ManualTaskPayload(task));
        }).RequireAuthorization("OperatorOrAdmin");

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
            // actor：保存actor值。
            var actor = context.User.Identity?.Name ?? "anonymous";
            // result：异步操作返回的 本次操作产生的结果。
            var result = await service.RunAsync(taskId, actor, cancellationToken);
            return Results.Ok(result);
        }).RequireAuthorization("OperatorOrAdmin");

        // 执行摘要只读，保留最近 100 次供手动任务页展开查看。
        api.MapGet("/manual-tasks/{taskId:guid}/executions", async (
            Guid taskId,
            ManualTaskService service,
            CancellationToken cancellationToken) =>
        {
            // executions：保存executions值。
            var executions = await service.GetExecutionsAsync(taskId, cancellationToken);
            return Results.Ok(executions);
        });

        // api：保存api值。
        return api;
    }
}
