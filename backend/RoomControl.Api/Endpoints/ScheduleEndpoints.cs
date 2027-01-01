using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定时任务接口：按任务组查看、创建、更新、删除、暂停/恢复、立即执行，并查询执行记录。</summary>
internal static class ScheduleEndpoints
{
    /// <summary>注册定时任务相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapScheduleEndpoints(this IEndpointRouteBuilder api)
    {
        // GET /api/schedules：返回全部定时任务，并带出所属教室、控制点名称与下次执行时间。
        api.MapGet("/schedules", async (ScheduleService service, CancellationToken cancellationToken) =>
        {
            var schedules = await service.GetAllAsync(cancellationToken);
            return Results.Ok(schedules.Select(schedule => new
            {
                schedule.Id,
                schedule.GroupId,
                schedule.JoinMappingId,
                RoomId = schedule.JoinMapping?.Controller?.RoomId,
                schedule.RoomName,
                schedule.JoinName,
                schedule.Name,
                schedule.Enabled,
                schedule.Kind,
                schedule.RunAtUtc,
                schedule.WeekdayMask,
                schedule.LocalTime,
                schedule.NextRunAtUtc,
                JoinMapping = schedule.JoinMapping is null
                    ? null
                    : new { schedule.JoinMapping.Id, schedule.JoinMapping.Name }
            }));
        });

        // POST /api/schedules：为多个控制点创建同一任务组，所有目标共享名称、触发时间或每周计划。
        api.MapPost("/schedules", async (
            ScheduleDefinitionRequest request,
            ScheduleService service,
            SiteTimeZone siteTimeZone,
            CancellationToken cancellationToken) =>
        {
            var (name, runAtUtc) = EndpointValidation.ValidateScheduleDefinition(request, siteTimeZone);
            var schedules = await service.CreateGroupAsync(
                request.JoinMappingIds,
                name,
                request.Kind,
                runAtUtc,
                request.WeekdayMask,
                request.LocalTime,
                cancellationToken);
            // 同组任务共享同一个 GroupId，取任意一项即可获得新建任务组 ID。
            var groupId = schedules[0].GroupId!.Value;
            return Results.Created(
                $"/api/schedules/groups/{groupId}",
                EndpointPayloads.ScheduleGroupPayload(groupId, schedules));
        }).RequireAuthorization("OperatorOrAdmin");

        // PUT /api/schedules/groups/{groupId}：整体替换任务组的目标控制点与触发计划，并重新计算下次执行时间。
        api.MapPut("/schedules/groups/{groupId:guid}", async (
            Guid groupId,
            ScheduleDefinitionRequest request,
            ScheduleService service,
            SiteTimeZone siteTimeZone,
            CancellationToken cancellationToken) =>
        {
            var (name, runAtUtc) = EndpointValidation.ValidateScheduleDefinition(request, siteTimeZone);
            var schedules = await service.UpdateGroupAsync(
                groupId,
                request.JoinMappingIds,
                name,
                request.Kind,
                runAtUtc,
                request.WeekdayMask,
                request.LocalTime,
                cancellationToken);
            return Results.Ok(EndpointPayloads.ScheduleGroupPayload(groupId, schedules));
        }).RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/schedules/groups/{groupId}：删除整个任务组及其执行记录。
        api.MapDelete("/schedules/groups/{groupId:guid}", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.DeleteGroupAsync(groupId, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/schedules/{scheduleId}：删除单条定时任务（同组其他任务保留）。
        api.MapDelete("/schedules/{scheduleId:guid}", async (
            Guid scheduleId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.DeleteAsync(scheduleId, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // 暂停保留任务定义与执行记录；恢复时按当前时间重算下一次执行。
        // POST /api/schedules/groups/{groupId}/pause：暂停任务组，保留定义与历史记录。
        api.MapPost("/schedules/groups/{groupId:guid}/pause", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.SetGroupEnabledAsync(groupId, false, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // POST /api/schedules/groups/{groupId}/resume：恢复任务组，并按当前时间重新计算下一次触发时间（不补跑暂停期间的触发）。
        api.MapPost("/schedules/groups/{groupId:guid}/resume", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.SetGroupEnabledAsync(groupId, true, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // POST /api/schedules/groups/{groupId}/run：立即执行一次任务组；不改变计划时间与启停状态，返回 202 与目标数量。
        api.MapPost("/schedules/groups/{groupId:guid}/run", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            var targetCount = await service.RunGroupOnceAsync(groupId, cancellationToken);
            return Results.Accepted(value: new { groupId, targetCount });
        })
            .WithName("RunScheduleGroupOnce")
            .WithSummary("立即执行定时任务组一次")
            .WithDescription("触发任务组的全部目标执行一次，不改变任务定义、启停状态或下次计划时间。")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound)
            .RequireAuthorization("OperatorOrAdmin");

        // 执行记录只读，保留最近 100 条供定时任务页展开查看；任务删除后记录一同清除。
        api.MapGet("/schedules/{scheduleId:guid}/executions", async (
            Guid scheduleId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var executions = await db.ScheduleExecutions.AsNoTracking()
                .Where(item => item.ScheduleId == scheduleId)
                .OrderByDescending(item => item.ScheduledAtUtc)
                .Take(Limits.RecentExecutionLimit)
                .ToListAsync(cancellationToken);
            return Results.Ok(executions);
        });

        return api;
    }
}
