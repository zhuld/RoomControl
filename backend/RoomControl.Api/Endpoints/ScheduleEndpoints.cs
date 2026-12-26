using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Schedule Endpoints相关的 HTTP API。</summary>
internal static class ScheduleEndpoints
{
    /// <summary>注册Schedule Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapScheduleEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/schedules", async (ScheduleService service, CancellationToken cancellationToken) =>
        {
            // schedules：保存schedules值。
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

        api.MapPost("/schedules", async (
            ScheduleDefinitionRequest request,
            ScheduleService service,
            SiteTimeZone siteTimeZone,
            CancellationToken cancellationToken) =>
        {
            var (name, runAtUtc) = EndpointHelpers.ValidateScheduleDefinition(request, siteTimeZone);
            // schedules：保存schedules值。
            var schedules = await service.CreateGroupAsync(
                request.JoinMappingIds,
                name,
                request.Kind,
                runAtUtc,
                request.WeekdayMask,
                request.LocalTime,
                cancellationToken);
            // groupId：group Id唯一标识。
            var groupId = schedules[0].GroupId!.Value;
            return Results.Created(
                $"/api/schedules/groups/{groupId}",
                EndpointHelpers.ScheduleGroupPayload(groupId, schedules));
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapPut("/schedules/groups/{groupId:guid}", async (
            Guid groupId,
            ScheduleDefinitionRequest request,
            ScheduleService service,
            SiteTimeZone siteTimeZone,
            CancellationToken cancellationToken) =>
        {
            var (name, runAtUtc) = EndpointHelpers.ValidateScheduleDefinition(request, siteTimeZone);
            // schedules：保存schedules值。
            var schedules = await service.UpdateGroupAsync(
                groupId,
                request.JoinMappingIds,
                name,
                request.Kind,
                runAtUtc,
                request.WeekdayMask,
                request.LocalTime,
                cancellationToken);
            return Results.Ok(EndpointHelpers.ScheduleGroupPayload(groupId, schedules));
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapDelete("/schedules/groups/{groupId:guid}", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.DeleteGroupAsync(groupId, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapDelete("/schedules/{scheduleId:guid}", async (
            Guid scheduleId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.DeleteAsync(scheduleId, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        // 暂停保留任务定义与执行记录；恢复时按当前时间重算下一次执行。
        api.MapPost("/schedules/groups/{groupId:guid}/pause", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.SetGroupEnabledAsync(groupId, false, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/schedules/groups/{groupId:guid}/resume", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            await service.SetGroupEnabledAsync(groupId, true, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/schedules/groups/{groupId:guid}/run", async (
            Guid groupId,
            ScheduleService service,
            CancellationToken cancellationToken) =>
        {
            // targetCount：异步操作返回的 target Count数量。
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
            // executions：保存executions值。
            var executions = await db.ScheduleExecutions.AsNoTracking()
                .Where(item => item.ScheduleId == scheduleId)
                .OrderByDescending(item => item.ScheduledAtUtc)
                .Take(Limits.RecentExecutionLimit)
                .ToListAsync(cancellationToken);
            return Results.Ok(executions);
        });

        // api：保存api值。
        return api;
    }
}
