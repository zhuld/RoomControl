using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>以数据库任务定义为准，恢复并对账 Quartz 运行时任务。</summary>
public sealed class ScheduleService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>Quartz 调度器工厂。</summary>
    ISchedulerFactory schedulerFactory,
    /// <summary>站点时区；任务墙上时间按此解释。</summary>
    SiteTimeZone siteTimeZone,
    /// <summary>日志记录器。</summary>
    ILogger<ScheduleService> logger)
{
    /// <summary>保存所属实例的reconciliation Lock状态。</summary>
    private readonly SemaphoreSlim _reconciliationLock = new(1, 1);

    /// <summary>启动时删除已不支持的映射任务，并为仍启用的任务重建 Quartz Job。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task RestoreAsync(CancellationToken cancellationToken)
    {
        // 应用启动时恢复已启用任务；已错过的一次性任务记为失败，不自动补发。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // unsupportedSchedules：保存unsupported Schedules值。
        var unsupportedSchedules = await db.Schedules
            .Include(item => item.JoinMapping)
            .Where(item => item.JoinMapping != null &&
                item.JoinMapping.Kind != JoinKind.Digital)
            .ToListAsync(cancellationToken);
        await DeleteAsync(db, unsupportedSchedules, cancellationToken);

        // schedules：保存schedules值。
        var schedules = await db.Schedules
            .Where(item => item.Enabled && item.JoinMappingId != null)
            .ToListAsync(cancellationToken);
        // now：保存now值。
        var now = DateTimeOffset.UtcNow;
        // schedule：当前循环迭代出的元素。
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
                    now, schedule.WeekdayMask, schedule.LocalTime, siteTimeZone.TimeZone);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        // repaired：保存repaired值。
        var repaired = await ReconcileAsync(cancellationToken);
        if (repaired > 0)
        {
            logger.LogWarning("Reconciled {Count} scheduled Quartz job(s) during startup.", repaired);
        }
    }

    /// <summary>以数据库任务定义为准，修复运行期间未成功同步到 Quartz 的任务。</summary>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        await _reconciliationLock.WaitAsync(cancellationToken);
        try
        {
            return await ReconcileCoreAsync(cancellationToken);
        }
        finally
        {
            _reconciliationLock.Release();
        }
    }

    /// <summary>执行Reconcile Core的具体处理。</summary>
    private async Task<int> ReconcileCoreAsync(CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
        var schedules = await db.Schedules.ToListAsync(cancellationToken);
        // schedulesById：schedules By Id唯一标识。
        var schedulesById = schedules.ToDictionary(schedule => schedule.Id);
        // scheduler：保存scheduler值。
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        // repaired：保存repaired值。
        var repaired = 0;

        // jobKey：当前循环迭代出的元素。
        foreach (var jobKey in await scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), cancellationToken))
        {
            if (!Guid.TryParse(jobKey.Name, out var scheduleId) ||
                (schedulesById.TryGetValue(scheduleId, out var schedule) &&
                 schedule.Enabled && schedule.JoinMappingId is not null))
            {
                continue;
            }

            if (await scheduler.DeleteJob(jobKey, cancellationToken))
            {
                repaired++;
            }
        }

        // executingJobs：保存executing Jobs值。
        var executingJobs = await scheduler.QueryFireInstances(
            new FireInstanceQuery { SchedulerInstanceId = scheduler.SchedulerInstanceId, Take = PagedQuery.All },
            cancellationToken);
        // schedule：当前循环迭代出的元素。
        foreach (var schedule in schedules.Where(item => item.Enabled && item.JoinMappingId is not null))
        {
            // jobKey：保存键值。
            var jobKey = new JobKey(schedule.Id.ToString());
            // job：保存job值。
            var job = await scheduler.GetJobDetail(jobKey, cancellationToken);
            if (job is not null &&
                string.Equals(
                    job.JobDataMap.GetString("definitionSignature"),
                    GetDefinitionSignature(schedule),
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (executingJobs.Items.Any(item => item.JobKey == jobKey))
            {
                continue;
            }

            if (schedule.Kind == ScheduleKind.Once &&
                schedule.RunAtUtc is { } runAt &&
                runAt <= DateTimeOffset.UtcNow)
            {
                await RecordMissedOneTimeScheduleAsync(db, schedule, DateTimeOffset.UtcNow, cancellationToken);
                repaired++;
                continue;
            }

            await ScheduleAsync(schedule, cancellationToken);
            repaired++;
        }

        if (repaired > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        // repaired：保存repaired值。
        return repaired;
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
        // mappings：保存mappings值。
        var mappings = await JoinMappingLoader.LoadTaskMappingsAsync(
            contextFactory, mappingIds, "定时任务", cancellationToken);
        // normalizedName：保存名称。
        var normalizedName = name.Trim();
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 同名任务会在列表与总览中无法区分，创建前先检查其他任务是否已使用该名称。
        if (await db.Schedules.AnyAsync(item => item.Name == normalizedName, cancellationToken))
        {
            throw new ConflictException($"定时任务「{normalizedName}」已存在，请使用其他名称。");
        }

        // 同一任务的多间教室共享 GroupId，各自保留独立 Job 与执行记录。
        var groupId = Guid.NewGuid();
        // schedules：保存schedules值。
        var schedules = mappings
            .Select(mapping => NewSchedule(
                groupId, mapping, normalizedName, kind, runAtUtc, weekdayMask, localTime, siteTimeZone.TimeZone))
            .ToList();
        db.Schedules.AddRange(schedules);
        await db.SaveChangesAsync(cancellationToken);
        await ReconcileAsync(cancellationToken);

        // schedules：保存schedules值。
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
        // mappings：保存mappings值。
        var mappings = await JoinMappingLoader.LoadTaskMappingsAsync(
            contextFactory, mappingIds, "定时任务", cancellationToken);
        // normalizedName：保存名称。
        var normalizedName = name.Trim();
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

        // existing：保存existing值。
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

        // wantedMappings：保存wanted Mappings值。
        var wantedMappings = mappings.ToDictionary(mapping => mapping.Id);
        // removed：保存removed值。
        var removed = existing
            .Where(item => item.JoinMappingId is null || !wantedMappings.ContainsKey(item.JoinMappingId.Value))
            .ToList();
        // kept：保存kept值。
        var kept = existing.Except(removed).ToList();
        // groupEnabled：保存group Enabled值。
        var groupEnabled = existing.FirstOrDefault()?.Enabled ?? true;

        // 从任务中移除的教室直接删除目标与其执行记录。
        if (removed.Count > 0)
        {
            // removedIds：保存removed Ids值。
            var removedIds = removed.Select(item => item.Id).ToArray();
            await db.ScheduleExecutions
                .Where(item => removedIds.Contains(item.ScheduleId))
                .ExecuteDeleteAsync(cancellationToken);
            db.Schedules.RemoveRange(removed);
        }

        // schedule：当前循环迭代出的元素。
        foreach (var schedule in kept)
        {
            schedule.GroupId = groupId;
            ApplyDefinition(
                schedule, normalizedName, kind, runAtUtc, weekdayMask, localTime,
                siteTimeZone.TimeZone, DateTimeOffset.UtcNow, schedule.Enabled);
        }

        // keptMappingIds：保存kept Mapping Ids值。
        var keptMappingIds = kept
            .Select(item => item.JoinMappingId!.Value)
            .ToHashSet();
        // 新增的教室沿用该组当前的启用状态，避免修改暂停中的任务时把个别目标悄悄启用。
        var created = mappings
            .Where(mapping => !keptMappingIds.Contains(mapping.Id))
            .Select(mapping => NewSchedule(
                groupId, mapping, normalizedName, kind, runAtUtc, weekdayMask, localTime, siteTimeZone.TimeZone))
            .ToList();
        // schedule：当前循环迭代出的元素。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
        var schedules = await LoadGroupAsync(db, groupId, cancellationToken);
        if (schedules.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        // schedule：当前循环迭代出的元素。
        foreach (var schedule in schedules)
        {
            if (enabled)
            {
                Resume(schedule, siteTimeZone.TimeZone);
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
        var schedules = await LoadGroupAsync(db, groupId, cancellationToken);
        if (schedules.Count == 0)
        {
            throw new KeyNotFoundException("任务不存在，可能已被删除。");
        }

        // scheduler：保存scheduler值。
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        // schedule：当前循环迭代出的元素。
        foreach (var schedule in schedules)
        {
            // jobKey：保存键值。
            var jobKey = new JobKey(schedule.Id.ToString());
            if (schedule.Enabled && await scheduler.Exists(jobKey, cancellationToken))
            {
                // overrideData：保存override Data值。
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
            // trigger：保存trigger值。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
        var schedules = await db.Schedules
            .Where(item => item.JoinMappingId == mappingId)
            .ToListAsync(cancellationToken);
        await DeleteAsync(db, schedules, cancellationToken);
    }

    /// <summary>中控或教室被删除时清理其全部控制点上的任务。</summary>
    public async Task DeleteForControllerAsync(Guid controllerId, CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedules：保存schedules值。
        var schedules = await db.Schedules
            .Where(item => item.JoinMapping != null && item.JoinMapping.ControllerId == controllerId)
            .ToListAsync(cancellationToken);
        await DeleteAsync(db, schedules, cancellationToken);
    }

    /// <summary>加载Group。</summary>
    private static Task<List<ControlSchedule>> LoadGroupAsync(
        ControlDbContext db,
        Guid groupId,
        CancellationToken cancellationToken) =>
        db.Schedules.WhereGroup(groupId).ToListAsync(cancellationToken);

    // 保留教室和 Join 名称快照，使映射删除后历史任务仍可识别。
    private static ControlSchedule NewSchedule(
        Guid groupId,
        JoinMapping mapping,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        TimeZoneInfo timeZone)
    {
        // schedule：新创建的 当前计划或计划项。
        var schedule = new ControlSchedule
        {
            GroupId = groupId,
            JoinMappingId = mapping.Id,
            JoinName = mapping.Name,
            RoomName = mapping.Controller.Room.Name,
            Enabled = true,
        };
        ApplyDefinition(
            schedule, name, kind, runAtUtc, weekdayMask, localTime, timeZone, DateTimeOffset.UtcNow, enabled: true);
        // schedule：当前计划或计划项。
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
        TimeZoneInfo timeZone,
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
                : WeeklyScheduleCalculator.GetNextOccurrence(now, weekdayMask, localTime, timeZone);
    }

    /// <summary>执行Schedule的具体处理。</summary>
    private async Task ScheduleAsync(ControlSchedule schedule, CancellationToken cancellationToken)
    {
        // scheduler：保存scheduler值。
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        // jobKey：保存键值。
        var jobKey = new JobKey(schedule.Id.ToString());
        await scheduler.DeleteJob(jobKey, cancellationToken);
        // job：保存job值。
        var job = JobBuilder.Create<ScheduledControlJob>()
            .WithIdentity(jobKey)
            .UsingJobData("scheduleId", schedule.Id.ToString())
            .UsingJobData("definitionSignature", GetDefinitionSignature(schedule))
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
            // cron：保存cron值。
            var cron = BuildWeeklyCron(schedule.WeekdayMask, schedule.LocalTime);
            triggerBuilder
                .StartAt(DateTimeOffset.UtcNow)
                .WithCronSchedule(cron, options => options.InTimeZone(siteTimeZone.TimeZone));
        }

        await scheduler.ScheduleJob(job, triggerBuilder.Build(), cancellationToken: cancellationToken);
    }

    /// <summary>获取Definition Signature。</summary>
    private static string GetDefinitionSignature(ControlSchedule schedule) =>
        $"{(int)schedule.Kind}:{schedule.RunAtUtc?.UtcDateTime.Ticks}:{schedule.WeekdayMask}:{schedule.LocalTime.Ticks}";

    /// <summary>执行构造Weekly Cron处理。</summary>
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

        // ids：保存ids值。
        var ids = schedules.Select(item => item.Id).ToArray();
        await db.ScheduleExecutions
            .Where(item => ids.Contains(item.ScheduleId))
            .ExecuteDeleteAsync(cancellationToken);
        db.Schedules.RemoveRange(schedules);
        await db.SaveChangesAsync(cancellationToken);

        await ReconcileAsync(cancellationToken);
    }

    // 恢复任务时重算下一次执行时间；一次性任务的时间已过则拒绝恢复。
    private static void Resume(ControlSchedule schedule, TimeZoneInfo timeZone)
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
                schedule.LocalTime,
                timeZone);
        }

        schedule.Enabled = true;
    }

    /// <summary>执行Record Missed One Time Schedule的具体处理。</summary>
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
