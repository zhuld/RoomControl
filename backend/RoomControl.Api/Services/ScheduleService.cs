using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>保存任务定义并将一次性或每周任务同步到 Quartz 调度器。</summary>
public sealed class ScheduleService(
    IDbContextFactory<ControlDbContext> contextFactory,
    ISchedulerFactory schedulerFactory,
    ILogger<ScheduleService> logger)
{
    /// <summary>启动时删除已不支持的映射任务，并为仍启用的任务重建 Quartz Job。</summary>
    public async Task RestoreAsync(CancellationToken cancellationToken)
    {
        // 应用启动时恢复已启用任务；已错过的一次性任务记为失败，不自动补发。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var unsupportedSchedules = await db.Schedules
            .Include(item => item.JoinMapping)
            .Where(item => item.JoinMapping != null &&
                item.JoinMapping.Kind != JoinKind.Digital)
            .ToListAsync(cancellationToken);
        await DeleteAsync(db, unsupportedSchedules, cancellationToken);

        var schedules = await db.Schedules
            .Where(item => item.Enabled && item.JoinMappingId != null)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var schedule in schedules)
        {
            if (schedule.Kind == ScheduleKind.Once && schedule.RunAtUtc <= now)
            {
                await RecordMissedOneTimeScheduleAsync(db, schedule, now, cancellationToken);
                continue;
            }

            if (schedule.Kind == ScheduleKind.Weekly)
            {
                schedule.NextRunAtUtc = WeeklyScheduleCalculator.GetNextOccurrence(
                    now, schedule.WeekdayMask, schedule.LocalTime);
            }

            await ScheduleAsync(schedule, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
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
        var mappings = await LoadMappingsAsync(mappingIds, cancellationToken);
        var normalizedName = name.Trim();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 同名任务会在列表与总览中无法区分，创建前先检查其他任务是否已使用该名称。
        if (await db.Schedules.AnyAsync(item => item.Name == normalizedName, cancellationToken))
        {
            throw new ConflictException($"自动任务「{normalizedName}」已存在，请使用其他名称。");
        }

        // 同一任务的多间教室共享 GroupId，各自保留独立 Job 与执行记录。
        var groupId = Guid.NewGuid();
        var schedules = mappings
            .Select(mapping => NewSchedule(groupId, mapping, normalizedName, kind, runAtUtc, weekdayMask, localTime))
            .ToList();
        db.Schedules.AddRange(schedules);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var schedule in schedules)
        {
            await ScheduleAsync(schedule, cancellationToken);
        }

        return schedules;
    }

    /// <summary>用请求中的控制点集合覆盖整组目标：保留交集、删除被移除目标及其执行记录、补齐新增目标。</summary>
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
        var mappings = await LoadMappingsAsync(mappingIds, cancellationToken);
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
            throw new ConflictException($"自动任务「{normalizedName}」已存在，请使用其他名称。");
        }

        var wantedMappings = mappings.ToDictionary(mapping => mapping.Id);
        var removed = existing
            .Where(item => item.JoinMappingId is null || !wantedMappings.ContainsKey(item.JoinMappingId.Value))
            .ToList();
        var kept = existing.Except(removed).ToList();

        // 从任务中移除的教室直接删除目标与其执行记录。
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
            ApplyDefinition(
                schedule, normalizedName, kind, runAtUtc, weekdayMask, localTime,
                DateTimeOffset.UtcNow, schedule.Enabled);
        }

        var keptMappingIds = kept
            .Select(item => item.JoinMappingId!.Value)
            .ToHashSet();
        // 新增的教室沿用该组当前的启用状态，避免修改暂停中的任务时把个别目标悄悄启用。
        var groupEnabled = kept.Count > 0 ? kept[0].Enabled : true;
        var created = mappings
            .Where(mapping => !keptMappingIds.Contains(mapping.Id))
            .Select(mapping => NewSchedule(groupId, mapping, normalizedName, kind, runAtUtc, weekdayMask, localTime))
            .ToList();
        foreach (var schedule in created)
        {
            schedule.Enabled = groupEnabled;
            if (!groupEnabled) schedule.NextRunAtUtc = null;
        }
        db.Schedules.AddRange(created);

        await db.SaveChangesAsync(cancellationToken);

        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        foreach (var schedule in removed)
        {
            await scheduler.DeleteJob(new JobKey(schedule.Id.ToString()), cancellationToken);
        }
        foreach (var schedule in kept.Concat(created))
        {
            if (schedule.Enabled)
            {
                await ScheduleAsync(schedule, cancellationToken);
            }
            else
            {
                await scheduler.DeleteJob(new JobKey(schedule.Id.ToString()), cancellationToken);
            }
        }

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

        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        foreach (var schedule in schedules)
        {
            if (enabled)
            {
                Resume(schedule);
                await ScheduleAsync(schedule, cancellationToken);
            }
            else
            {
                schedule.Enabled = false;
                schedule.NextRunAtUtc = null;
                await scheduler.DeleteJob(new JobKey(schedule.Id.ToString()), cancellationToken);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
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

    private static Task<List<ControlSchedule>> LoadGroupAsync(
        ControlDbContext db,
        Guid groupId,
        CancellationToken cancellationToken) =>
        db.Schedules.WhereGroup(groupId).ToListAsync(cancellationToken);

    private async Task<List<JoinMapping>> LoadMappingsAsync(
        IReadOnlyList<Guid> mappingIds,
        CancellationToken cancellationToken)
    {
        var ids = mappingIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            throw new ArgumentException("至少需要选择一个控制点。");
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mappings = await db.JoinMappings.AsNoTracking()
            .Include(item => item.Controller)
            .ThenInclude(item => item.Room)
            .Where(item => ids.Contains(item.Id))
            .ToListAsync(cancellationToken);
        if (mappings.Count != ids.Length)
        {
            throw new KeyNotFoundException("控制点不存在，可能已被删除。");
        }
        if (mappings.Any(item => item.Kind != JoinKind.Digital))
        {
            throw new ConflictException("自动任务需要数字控制点。");
        }

        return mappings;
    }

    // 保留教室和 Join 名称快照，使映射删除后历史任务仍可识别。
    private static ControlSchedule NewSchedule(
        Guid groupId,
        JoinMapping mapping,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime)
    {
        var schedule = new ControlSchedule
        {
            GroupId = groupId,
            JoinMappingId = mapping.Id,
            JoinName = mapping.Name,
            RoomName = mapping.Controller.Room.Name,
            Enabled = true,
        };
        ApplyDefinition(schedule, name, kind, runAtUtc, weekdayMask, localTime, DateTimeOffset.UtcNow, enabled: true);
        return schedule;
    }

    /// <summary>写入任务定义并按启停状态重算下一次执行时间；配置导入复用同一套规则。</summary>
    internal static void ApplyDefinition(
        ControlSchedule schedule,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        DateTimeOffset now,
        bool enabled)
    {
        schedule.Name = name;
        schedule.Kind = kind;
        schedule.RunAtUtc = kind == ScheduleKind.Once ? runAtUtc : null;
        schedule.WeekdayMask = kind == ScheduleKind.Weekly ? weekdayMask : 0;
        schedule.LocalTime = kind == ScheduleKind.Weekly ? localTime : TimeSpan.Zero;
        schedule.NextRunAtUtc = !enabled
            ? null
            : kind == ScheduleKind.Once
                ? runAtUtc
                : WeeklyScheduleCalculator.GetNextOccurrence(now, weekdayMask, localTime);
    }

    private async Task ScheduleAsync(ControlSchedule schedule, CancellationToken cancellationToken)
    {
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        var jobKey = new JobKey(schedule.Id.ToString());
        await scheduler.DeleteJob(jobKey, cancellationToken);
        var job = JobBuilder.Create<ScheduledControlJob>()
            .WithIdentity(jobKey)
            .UsingJobData("scheduleId", schedule.Id.ToString())
            .Build();

        // 每次更新先删除同 ID 旧 Job，避免重复触发器残留。
        var triggerBuilder = TriggerBuilder.Create()
            .WithIdentity($"schedule-{schedule.Id}")
            .ForJob(job);
        if (schedule.Kind == ScheduleKind.Once)
        {
            triggerBuilder.StartAt(schedule.RunAtUtc!.Value);
        }
        else
        {
            var cron = BuildWeeklyCron(schedule.WeekdayMask, schedule.LocalTime);
            triggerBuilder
                .StartAt(DateTimeOffset.UtcNow)
                .WithCronSchedule(cron);
        }

        await scheduler.ScheduleJob(job, triggerBuilder.Build(), cancellationToken);
    }

    private static string BuildWeeklyCron(int weekdayMask, TimeSpan localTime)
    {
        // Quartz 的星期编号从 1（周日）开始，而应用位掩码从 DayOfWeek 的 0 开始。
        var days = Enumerable.Range(0, 7)
            .Where(day => (weekdayMask & (1 << day)) != 0)
            .Select(day => (day + 1).ToString())
            .ToArray();
        return $"{localTime.Seconds} {localTime.Minutes} {localTime.Hours} ? * {string.Join(",", days)}";
    }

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

        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        foreach (var schedule in schedules)
        {
            await scheduler.DeleteJob(new JobKey(schedule.Id.ToString()), cancellationToken);
        }
    }

    // 恢复任务时重算下一次执行时间；一次性任务的时间已过则拒绝恢复。
    private static void Resume(ControlSchedule schedule)
    {
        if (schedule.Kind == ScheduleKind.Once)
        {
            if (schedule.RunAtUtc is not { } runAt || runAt <= DateTimeOffset.UtcNow)
            {
                throw new ConflictException($"任务「{schedule.Name}」的一次性执行时间已过，请先修改执行时间再恢复。");
            }

            schedule.NextRunAtUtc = runAt;
        }
        else
        {
            schedule.NextRunAtUtc = WeeklyScheduleCalculator.GetNextOccurrence(
                DateTimeOffset.UtcNow,
                schedule.WeekdayMask,
                schedule.LocalTime);
        }

        schedule.Enabled = true;
    }

    private async Task RecordMissedOneTimeScheduleAsync(
        ControlDbContext db,
        ControlSchedule schedule,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        schedule.Enabled = false;
        schedule.NextRunAtUtc = null;
        if (schedule.RunAtUtc is not { } scheduledAt ||
            await db.ScheduleExecutions.AnyAsync(
                item => item.ScheduleId == schedule.Id && item.ScheduledAtUtc == scheduledAt,
                cancellationToken))
        {
            return;
        }

        db.ScheduleExecutions.Add(new ScheduleExecution
        {
            ScheduleId = schedule.Id,
            ScheduledAtUtc = scheduledAt,
            CompletedAtUtc = now,
            Status = "Failed",
            Error = "任务到期时平台未运行，未自动补发。"
        });
        // 错过的一次性任务同样留痕；同组多间教室只记录一条，避免启动时刷屏。
        var audit = await ScheduleAudit.ResolveGroupAsync(db, schedule, cancellationToken);
        if (audit.IsLeader)
        {
            db.AuditLogs.Add(new AuditLog
            {
                Category = AuditLogCategories.Schedule,
                Action = ScheduleAudit.MissedAction,
                Target = audit.Target,
                Actor = "系统",
                StatusCode = StatusCodes.Status503ServiceUnavailable,
                OccurredAtUtc = now,
            });
        }
        logger.LogWarning("One-time schedule {ScheduleId} expired while the platform was stopped.", schedule.Id);
    }
}
