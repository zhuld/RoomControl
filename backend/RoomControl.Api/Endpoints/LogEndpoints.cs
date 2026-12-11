using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

internal static class LogEndpoints
{
    public static IEndpointRouteBuilder MapLogEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/logs", async (
            string? category,
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? limit,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (!string.IsNullOrWhiteSpace(category) && !AuditLogCategories.Contains(category))
            {
                throw new ArgumentException("不支持的日志分类。");
            }
            if (from is not null && to is not null && from > to)
            {
                throw new ArgumentException("开始时间不能晚于结束时间。");
            }

            var query = db.AuditLogs.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(category))
            {
                query = query.Where(log => log.Category == category);
            }
            if (from is { } fromValue)
            {
                query = query.Where(log => log.OccurredAtUtc >= fromValue);
            }
            if (to is { } toValue)
            {
                query = query.Where(log => log.OccurredAtUtc <= toValue);
            }

            IQueryable<AuditLog> page = query.OrderByDescending(log => log.OccurredAtUtc);
            // 未指定 limit 时返回全部保留记录；limit 仅供调用方主动限制条数，不再有 500 条上限。
            if (limit is { } pageSize)
            {
                page = page.Take(Math.Max(pageSize, 1));
            }

            var logs = await page
                .Select(log => new
                {
                    log.Id,
                    log.Category,
                    log.Action,
                    log.Target,
                    log.Actor,
                    log.StatusCode,
                    log.OccurredAtUtc
                })
                .ToListAsync(cancellationToken);
            // 旧记录保存接口模板；在服务端统一翻译，前端不再维护一份动作名称副本。
            return Results.Ok(logs.Select(log => new
            {
                log.Id,
                log.Category,
                Action = AuditLogActions.Localize(log.Action),
                log.Target,
                log.Actor,
                log.StatusCode,
                log.OccurredAtUtc
            }));
        }).RequireAuthorization("OperatorOrAdmin");

        // 操作记录页的日期选择器用：按调用方时区汇总区间内有记录的日期。
        api.MapGet("/logs/days", async (
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? utcOffsetMinutes,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (from is not { } fromValue || to is not { } toValue)
            {
                throw new ArgumentException("需要同时提供开始时间与结束时间。");
            }
            if (fromValue > toValue)
            {
                throw new ArgumentException("开始时间不能晚于结束时间。");
            }
            var offsetMinutes = utcOffsetMinutes ?? 0;
            if (offsetMinutes is < -Limits.MaxTimezoneOffsetMinutes or > Limits.MaxTimezoneOffsetMinutes)
            {
                throw new ArgumentException(
                    $"时区偏移需在 -{Limits.MaxTimezoneOffsetMinutes} 到 {Limits.MaxTimezoneOffsetMinutes} 分钟之间。");
            }

            var timestamps = await db.AuditLogs.AsNoTracking()
                .Where(log => log.OccurredAtUtc >= fromValue && log.OccurredAtUtc <= toValue)
                .Select(log => log.OccurredAtUtc)
                .ToListAsync(cancellationToken);
            return Results.Ok(AuditLogDaySummary.Build(timestamps, TimeSpan.FromMinutes(offsetMinutes)));
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapGet("/logs/settings", async (
            AuditLogRetentionService retentionService,
            CancellationToken cancellationToken) =>
        {
            var retentionDays = await retentionService.GetRetentionDaysAsync(cancellationToken);
            return Results.Ok(new { RetentionDays = retentionDays });
        }).RequireAuthorization("AdminOnly");

        api.MapPut("/logs/settings", async (
            UpdateLogSettingsRequest request,
            AuditLogRetentionService retentionService,
            CancellationToken cancellationToken) =>
        {
            try
            {
                await retentionService.SetRetentionDaysAsync(request.RetentionDays, cancellationToken);
                // 保存后立即按新策略清理，避免过期记录保留到下一次定时清理。
                await retentionService.PurgeExpiredAsync(cancellationToken);
                return Results.Ok(new { RetentionDays = request.RetentionDays });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { detail = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        return api;
    }
}

