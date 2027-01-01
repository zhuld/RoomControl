using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>以数据库任务定义为准，恢复、重建并对账 Quartz 运行时任务。</summary>
internal sealed class ScheduleReconciler(
    IDbContextFactory<ControlDbContext> contextFactory,
    ISchedulerFactory schedulerFactory,
    SiteTimeZone siteTimeZone,
    ILogger logger)
{
    // 串行化启停/更新时间计算与 Quartz 对账，避免并发修改任务定义与触发器。
    private readonly SemaphoreSlim _reconciliationLock = new(1, 1);

    /// <summary>启动时删除已不支持的映射任务，并为仍启用的任务重建 Quartz Job。</summary>
    public async Task RestoreAsync(CancellationToken cancellationToken)
    {
        // 应用启动时恢复已启用任务；已错过的一次性任务记为失败，不自动补发。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 模拟量与串口 Join 不支持定时脉冲下发，遗留任务在启动时清理。
        var unsupportedSchedules = await db.Schedules
            .Include(item => item.JoinMapping)
            .Where(item => item.JoinMapping != null &&
                item.JoinMapping.Kind != JoinKind.Digital)
            .ToListAsync(cancellationToken);
        if (unsupportedSchedules.Count > 0)
        {
            var unsupportedIds = unsupportedSchedules.Select(item => item.Id).ToArray();
            await db.ScheduleExecutions
                .Where(item => unsupportedIds.Contains(item.ScheduleId))
                .ExecuteDeleteAsync(cancellationToken);
            db.Schedules.RemoveRange(unsupportedSchedules);
        }

        var schedules = await db.Schedules
            .Where(item => item.Enabled && item.JoinMappingId != null)
            .ToListAsync(cancellationToken);
        // 以当前 UTC 时间作为下次执行时间的计算基准。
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
                    now, schedule.WeekdayMask, schedule.LocalTime, siteTimeZone.TimeZone);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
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

    /// <summary>
    /// 对账核心流程：删除 Quartz 中已无对应启用任务的 Job，并重建定义签名不一致或缺失的 Job；
    /// 已到期的一次性任务不再补建 Job，而是记录错过执行。返回修复的任务数量。
    /// </summary>
    private async Task<int> ReconcileCoreAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await db.Schedules.ToListAsync(cancellationToken);
        var schedulesById = schedules.ToDictionary(schedule => schedule.Id);
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        var repaired = 0;

        // 清理数据库中已不存在、已禁用或已失去控制点的孤儿 Quartz Job；
        // 跳过“立即执行”创建的临时 Job（run-once-*）以及其他非任务 Id 的 Job，避免误删正在执行的一次性触发。
        foreach (var jobKey in await scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), cancellationToken))
        {
            if (jobKey.Name.StartsWith("run-once-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!Guid.TryParse(jobKey.Name, out var scheduleId))
            {
                continue;
            }
            if (schedulesById.TryGetValue(scheduleId, out var schedule) &&
                schedule.Enabled && schedule.JoinMappingId is not null)
            {
                continue;
            }

            if (await scheduler.DeleteJob(jobKey, cancellationToken))
            {
                repaired++;
            }
        }

        // 查询正在触发中的 Job，避免在对账时替换正在执行的触发器。
        var executingJobs = await scheduler.QueryFireInstances(
            new FireInstanceQuery { SchedulerInstanceId = scheduler.SchedulerInstanceId, Take = PagedQuery.All },
            cancellationToken);
        foreach (var schedule in schedules.Where(item => item.Enabled && item.JoinMappingId is not null))
        {
            var jobKey = new JobKey(schedule.Id.ToString());
            var job = await scheduler.GetJobDetail(jobKey, cancellationToken);
            if (job is not null &&
                string.Equals(
                    job.JobDataMap.GetString("definitionSignature"),
                    ScheduleDefinitionRules.GetDefinitionSignature(schedule),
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

        return repaired;
    }

    /// <summary>按任务定义重建 Quartz Job 与触发器：一次性任务使用 StartAt，每周任务使用站点时区 Cron。</summary>
    private async Task ScheduleAsync(ControlSchedule schedule, CancellationToken cancellationToken)
    {
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        var jobKey = new JobKey(schedule.Id.ToString());
        await scheduler.DeleteJob(jobKey, cancellationToken);
        var job = JobBuilder.Create<ScheduledControlJob>()
            .WithIdentity(jobKey)
            .UsingJobData("scheduleId", schedule.Id.ToString())
            .UsingJobData("definitionSignature", ScheduleDefinitionRules.GetDefinitionSignature(schedule))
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
            var cron = ScheduleDefinitionRules.BuildWeeklyCron(schedule.WeekdayMask, schedule.LocalTime);
            triggerBuilder
                .StartAt(DateTimeOffset.UtcNow)
                .WithCronSchedule(cron, options => options.InTimeZone(siteTimeZone.TimeZone));
        }

        await scheduler.ScheduleJob(job, triggerBuilder.Build(), cancellationToken: cancellationToken);
    }

    /// <summary>一次性任务在停机期间到期时：停用任务、写入失败执行记录，并仅由同组领队目标记一条审计日志。</summary>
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
