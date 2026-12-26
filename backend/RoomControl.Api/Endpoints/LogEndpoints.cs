using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Log Endpoints相关的 HTTP API。</summary>
internal static class LogEndpoints
{
    // 服务端强制分页，避免长期运行后一次返回全部保留日志。
    private const int DefaultPageSize = 200;
    /// <summary>编译时常量；初始化值为 500。</summary>
    private const int MaxPageSize = 500;

    /// <summary>注册Log Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapLogEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/logs", async (
            string? category,
            string? q,
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? limit,
            int? offset,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            ValidateFilters(category, from, to);
            // query：组合后的查询或筛选条件。
            var query = ApplyFilters(db.AuditLogs.AsNoTracking(), category, q, from, to);

            // pageSize：保存page Size值。
            var pageSize = Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize);
            // skip：保存skip值。
            var skip = Math.Max(offset ?? 0, 0);
            // total：保存total值。
            var total = await query.CountAsync(cancellationToken);

            // logs：保存logs值。
            var logs = await query
                .OrderByDescending(log => log.OccurredAtUtc)
                .ThenByDescending(log => log.Id)
                .Skip(skip)
                .Take(pageSize)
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
            var items = logs
                .Select(log => new AuditLogEntryResponse(
                    log.Id,
                    log.Category,
                    AuditLogActions.Localize(log.Action),
                    log.Target,
                    log.Actor,
                    log.StatusCode,
                    log.OccurredAtUtc))
                .ToArray();
            return Results.Ok(new AuditLogPageResponse(items, total, pageSize, skip));
        })
            .Produces<AuditLogPageResponse>()
            .RequireAuthorization("OperatorOrAdmin");

        // 分类计数与列表使用同一组筛选条件，避免分页后只能统计当前页。
        api.MapGet("/logs/counts", async (
            string? q,
            DateTimeOffset? from,
            DateTimeOffset? to,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            ValidateFilters(null, from, to);
            // query：组合后的查询或筛选条件。
            var query = ApplyFilters(db.AuditLogs.AsNoTracking(), null, q, from, to);
            // total：保存total值。
            var total = await query.CountAsync(cancellationToken);
            // categories：保存categories值。
            var categories = await query
                .GroupBy(log => log.Category)
                .Select(group => new AuditLogCategoryCountResponse(group.Key, group.Count()))
                .ToListAsync(cancellationToken);
            return Results.Ok(new AuditLogCountsResponse(total, categories));
        })
            .Produces<AuditLogCountsResponse>()
            .RequireAuthorization("OperatorOrAdmin");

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
            // offsetMinutes：保存offset Minutes值。
            var offsetMinutes = utcOffsetMinutes ?? 0;
            if (offsetMinutes is < -Limits.MaxTimezoneOffsetMinutes or > Limits.MaxTimezoneOffsetMinutes)
            {
                throw new ArgumentException(
                    $"时区偏移需在 -{Limits.MaxTimezoneOffsetMinutes} 到 {Limits.MaxTimezoneOffsetMinutes} 分钟之间。");
            }

            // 流式归并到自然日，内存中只保留日期计数，不把区间内的全部时间戳读入列表。
            var timestamps = db.AuditLogs.AsNoTracking()
                .Where(log => log.OccurredAtUtc >= fromValue && log.OccurredAtUtc <= toValue)
                .Select(log => log.OccurredAtUtc)
                .AsAsyncEnumerable();
            return Results.Ok(await AuditLogDaySummary.BuildAsync(
                timestamps,
                TimeSpan.FromMinutes(offsetMinutes),
                cancellationToken));
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapGet("/logs/settings", async (
            AuditLogRetentionService retentionService,
            CancellationToken cancellationToken) =>
        {
            // retentionDays：保存retention Days值。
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
            // ex：当前捕获并用于诊断的异常对象。
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { detail = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        // api：保存api值。
        return api;
    }

    /// <summary>验证Filters是否满足约束。</summary>
    private static void ValidateFilters(string? category, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (!string.IsNullOrWhiteSpace(category) && !AuditLogCategories.Contains(category))
        {
            throw new ArgumentException("不支持的日志分类。");
        }
        if (from is not null && to is not null && from > to)
        {
            throw new ArgumentException("开始时间不能晚于结束时间。");
        }
    }

    /// <summary>应用Filters并更新当前状态。</summary>
    private static IQueryable<AuditLog> ApplyFilters(
        IQueryable<AuditLog> query,
        string? category,
        string? q,
        DateTimeOffset? from,
        DateTimeOffset? to)
    {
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
        if (!string.IsNullOrWhiteSpace(q))
        {
            // SQLite 的 lower() 对 ASCII 有效；中文本身没有大小写，保持包含匹配即可。
            var term = q.Trim().ToLowerInvariant();
            query = query.Where(log =>
                log.Action.ToLower().Contains(term) ||
                log.Target.ToLower().Contains(term) ||
                log.Actor.ToLower().Contains(term));
        }
        // query：组合后的查询或筛选条件。
        return query;
    }
}
