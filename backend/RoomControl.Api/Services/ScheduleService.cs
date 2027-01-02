using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>维护定时任务组定义，并将任务变更同步到 Quartz 运行时。</summary>
public sealed class ScheduleService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>Quartz 调度器工厂。</summary>
    ISchedulerFactory schedulerFactory,
    /// <summary>站点时区；任务墙上时间按此解释。</summary>
    SiteTimeZone siteTimeZone,
    /// <summary>日志记录器。</summary>
    ILogger<ScheduleService> logger,
    IConfiguration? configuration = null,
    IHttpClientFactory? httpClientFactory = null)
{
    private readonly ScheduleReconciler _reconciler = new(contextFactory, schedulerFactory, siteTimeZone, logger);
    private readonly bool _schedulerRemote =
        SchedulerHostConfiguration.IsRemote(configuration ?? new ConfigurationBuilder().Build());
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;

    /// <summary>启动时删除已不支持的映射任务，并为仍启用的任务重建 Quartz Job。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task RestoreAsync(CancellationToken cancellationToken) =>
        _schedulerRemote
            ? Task.CompletedTask
            : _reconciler.RestoreAsync(cancellationToken);

    /// <summary>以数据库任务定义为准，修复运行期间未成功同步到 Quartz 的任务。</summary>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (!_schedulerRemote)
        {
            return await _reconciler.ReconcileAsync(cancellationToken);
        }

        var client = _httpClientFactory?.CreateClient("SchedulerHost")
            ?? throw new InvalidOperationException("SchedulerHost: HTTP 客户端未注册。");
        try
        {
            using var response = await client.PostAsync(
                "internal/scheduler/v1/reconcile", content: null, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<int>(cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Failed to notify the scheduler; periodic reconciliation will retry.");
            return 0;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Scheduler notification timed out; periodic reconciliation will retry.");
            return 0;
        }
    }

    /// <summary>为一组控制点创建共享 GroupId 的任务目标，每个目标拥有独立 Job 与执行记录。</summary>
    public async Task<IReadOnlyList<ControlSchedule>> CreateGroupAsync(
        IReadOnlyList<Guid> mappingIds,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        CancellationToken cancellationToken)
    {
        var mappings = await JoinMappingLoader.LoadTaskMappingsAsync(
            contextFactory, mappingIds, "定时任务", cancellationToken);
        var normalizedName = name.Trim();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 同名任务会在列表与总览中无法区分，创建前先检查其他任务是否已使用该名称。
        if (await db.Schedules.AnyAsync(item => item.Name == normalizedName, cancellationToken))
        {
            throw new ConflictException($"定时任务「{normalizedName}」已存在，请使用其他名称。");
        }

        // 同一任务的多间教室共享 GroupId，各自保留独立 Job 与执行记录。
        var groupId = Guid.NewGuid();
        var schedules = mappings
            .Select(mapping => ScheduleDefinitionRules.NewSchedule(
                groupId, mapping, normalizedName, kind, runAtUtc, weekdayMask, localTime, siteTimeZone.TimeZone))
            .ToList();
        db.Schedules.AddRange(schedules);
        await db.SaveChangesAsync(cancellationToken);
        await ReconcileAsync(cancellationToken);

        return schedules;
    }

    /// <summary>用请求中的控制点集合覆盖整组目标：保留交集、删除被删除目标及其执行记录、补齐新增目标。</summary>
    public async Task<IReadOnlyList<ControlSchedule>> UpdateGroupAsync(
        Guid groupId,
        IReadOnlyList<Guid> mappingIds,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        CancellationToken cancellationToken)
    {
        var mappings = await JoinMappingLoader.LoadTaskMappingsAsync(
            contextFactory, mappingIds, "定时任务", cancellationToken);
        var normalizedName = name.Trim();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

        var existing = await LoadGroupAsync(db, groupId, cancellationToken);
        if (existing.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        // 改名时排除当前组；旧版单目标任务没有 GroupId，用目标自身 Id 判定。
        if (await db.Schedules.AnyAsync(
                item => item.Name == normalizedName &&
                    item.Id != groupId &&
                    (item.GroupId == null || item.GroupId != groupId),
                cancellationToken))
        {
            throw new ConflictException($"定时任务「{normalizedName}」已存在，请使用其他名称。");
        }

        // 按目标控制点集合把现有任务划分为需要删除与继续保留的两部分。
        var wantedMappings = mappings.ToDictionary(mapping => mapping.Id);
        var removed = existing
            .Where(item => item.JoinMappingId is null || !wantedMappings.ContainsKey(item.JoinMappingId.Value))
            .ToList();
        var kept = existing.Except(removed).ToList();
        var groupEnabled = existing.FirstOrDefault()?.Enabled ?? true;

        // 从任务中删除的教室直接删除目标与其执行记录。
        if (removed.Count > 0)
        {
            var removedIds = removed.Select(item => item.Id).ToArray();
            await db.ScheduleExecutions
                .Where(item => removedIds.Contains(item.ScheduleId))
                .ExecuteDeleteAsync(cancellationToken);
            db.Schedules.RemoveRange(removed);
        }

        foreach (var schedule in kept)
        {
            schedule.GroupId = groupId;
            ScheduleDefinitionRules.ApplyDefinition(
                schedule, normalizedName, kind, runAtUtc, weekdayMask, localTime,
                siteTimeZone.TimeZone, DateTimeOffset.UtcNow, schedule.Enabled);
        }

        var keptMappingIds = kept
            .Select(item => item.JoinMappingId!.Value)
            .ToHashSet();
        // 新增的教室沿用该组当前的启用状态，避免修改暂停中的任务时把个别目标悄悄启用。
        var created = mappings
            .Where(mapping => !keptMappingIds.Contains(mapping.Id))
            .Select(mapping => ScheduleDefinitionRules.NewSchedule(
                groupId, mapping, normalizedName, kind, runAtUtc, weekdayMask, localTime, siteTimeZone.TimeZone))
            .ToList();
        foreach (var schedule in created)
        {
            schedule.Enabled = groupEnabled;
            if (!groupEnabled) schedule.NextRunAtUtc = null;
        }
        db.Schedules.AddRange(created);

        await db.SaveChangesAsync(cancellationToken);

        await ReconcileAsync(cancellationToken);

        return kept.Concat(created).ToList();
    }

    /// <summary>读取全部任务目标，携带控制点与所属教室，供接口组装响应。</summary>
    public async Task<IReadOnlyList<ControlSchedule>> GetAllAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Schedules.AsNoTracking()
            .Include(item => item.JoinMapping)
            .ThenInclude(item => item!.Controller)
            .OrderBy(item => item.NextRunAtUtc)
            .ToListAsync(cancellationToken);
    }

    /// <summary>暂停或恢复整组任务；恢复时重算下一次执行时间。</summary>
    public async Task SetGroupEnabledAsync(Guid groupId, bool enabled, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await LoadGroupAsync(db, groupId, cancellationToken);
        if (schedules.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        foreach (var schedule in schedules)
        {
            if (enabled)
            {
                ScheduleDefinitionRules.Resume(schedule, siteTimeZone.TimeZone);
            }
            else
            {
                schedule.Enabled = false;
                schedule.NextRunAtUtc = null;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await ReconcileAsync(cancellationToken);
    }

    /// <summary>立即触发整组任务一次，不改变任务定义、启停状态或下次计划时间。</summary>
    public async Task<int> RunGroupOnceAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await LoadGroupAsync(db, groupId, cancellationToken);
        if (schedules.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        if (_schedulerRemote)
        {
            var client = _httpClientFactory?.CreateClient("SchedulerHost")
                ?? throw new InvalidOperationException("SchedulerHost: HTTP 客户端未注册。");
            foreach (var schedule in schedules)
            {
                using var response = await client.PostAsync(
                    $"internal/scheduler/v1/run/{schedule.Id:D}",
                    content: null,
                    cancellationToken);
                response.EnsureSuccessStatusCode();
            }

            return schedules.Count;
        }

        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        foreach (var schedule in schedules)
        {
            var jobKey = new JobKey(schedule.Id.ToString());
            if (schedule.Enabled && await scheduler.Exists(jobKey, cancellationToken))
            {
                // runOnce 覆盖数据让任务跳过计划时间与状态校验，立即执行一次。
                var overrideData = new JobDataMap { ["runOnce"] = "true" };
                await scheduler.TriggerJob(jobKey, overrideData, cancellationToken);
                continue;
            }

            // 暂停或已完成的一次性任务没有注册 Job；用临时 Job 仍复用相同执行与审计逻辑。
            var temporaryJob = JobBuilder.Create<ScheduledControlJob>()
                .WithIdentity($"run-once-{Guid.NewGuid():N}")
                .UsingJobData("scheduleId", schedule.Id.ToString())
                .UsingJobData("runOnce", "true")
                .Build();
            var trigger = TriggerBuilder.Create()
                .WithIdentity($"run-once-trigger-{Guid.NewGuid():N}")
                .ForJob(temporaryJob)
                .StartNow()
                .Build();
            await scheduler.ScheduleJob(temporaryJob, trigger, cancellationToken: cancellationToken);
        }

        return schedules.Count;
    }

    /// <summary>删除整组任务及其全部执行记录；组不存在时抛出 <see cref="KeyNotFoundException"/>。</summary>
    public async Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await LoadGroupAsync(db, groupId, cancellationToken);
        if (schedules.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        await DeleteAsync(db, schedules, cancellationToken);
    }

    /// <summary>删除单个任务目标（某间教室）及其执行记录。</summary>
    public async Task DeleteAsync(Guid scheduleId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.Schedules
            .Where(item => item.Id == scheduleId)
            .ToListAsync(cancellationToken);
        if (schedules.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        await DeleteAsync(db, schedules, cancellationToken);
    }

    /// <summary>控制点被删除时清理指向它的任务，避免留下无法执行的孤儿目标。</summary>
    public async Task DeleteForJoinMappingAsync(Guid mappingId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.Schedules
            .Where(item => item.JoinMappingId == mappingId)
            .ToListAsync(cancellationToken);
        await DeleteAsync(db, schedules, cancellationToken);
    }

    /// <summary>中控或教室被删除时清理其全部控制点上的任务。</summary>
    public async Task DeleteForControllerAsync(Guid controllerId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.Schedules
            .Where(item => item.JoinMapping != null && item.JoinMapping.ControllerId == controllerId)
            .ToListAsync(cancellationToken);
        await DeleteAsync(db, schedules, cancellationToken);
    }

    /// <summary>加载任务组全部目标；兼容旧版无 GroupId 时以任务 Id 作为组 Id 的查询规则。</summary>
    private static Task<List<ControlSchedule>> LoadGroupAsync(
        ControlDbContext db,
        Guid groupId,
        CancellationToken cancellationToken) =>
        db.Schedules.WhereGroup(groupId).ToListAsync(cancellationToken);

    /// <summary>写入任务定义并按启停状态重算下一次执行时间；配置导入复用同一套规则。</summary>
    internal static void ApplyDefinition(
        ControlSchedule schedule,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        TimeZoneInfo timeZone,
        DateTimeOffset now,
        bool enabled) =>
        ScheduleDefinitionRules.ApplyDefinition(
            schedule, name, kind, runAtUtc, weekdayMask, localTime, timeZone, now, enabled);

    // 删除任务同时清理其执行记录与 Quartz Job。
    private async Task DeleteAsync(
        ControlDbContext db,
        IReadOnlyCollection<ControlSchedule> schedules,
        CancellationToken cancellationToken)
    {
        if (schedules.Count == 0)
        {
            return;
        }

        var ids = schedules.Select(item => item.Id).ToArray();
        await db.ScheduleExecutions
            .Where(item => ids.Contains(item.ScheduleId))
            .ExecuteDeleteAsync(cancellationToken);
        db.Schedules.RemoveRange(schedules);
        await db.SaveChangesAsync(cancellationToken);

        await ReconcileAsync(cancellationToken);
    }
}
