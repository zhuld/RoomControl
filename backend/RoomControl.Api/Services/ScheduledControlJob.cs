using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>Quartz 执行入口；记录执行结果与每条下发指令的操作记录，并推进重复任务的下次执行时间。</summary>
/// <summary>执行Scheduled Control Job的定时或后台任务。</summary>
/// <summary>执行Scheduled Control Job的具体处理。</summary>
/// <summary>执行Scheduled Control Job的定时或后台任务。</summary>
/// <summary>执行Scheduled Control Job的具体处理。</summary>
[DisallowConcurrentExecution]
public sealed class ScheduledControlJob(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>控制命令发送器。</summary>
    IControlCommandSender connectionService,
    /// <summary>审计日志写入器。</summary>
    AuditLogWriter auditLogWriter,
    /// <summary>站点时区。</summary>
    SiteTimeZone siteTimeZone,
    /// <summary>日志记录器。</summary>
    ILogger<ScheduledControlJob> logger) : IJob
{
    /// <summary>执行执行Execute处理。</summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        // 从 Job 数据中读取稳定 ID，再以数据库当前状态为准决定是否执行。
        if (!Guid.TryParse(context.MergedJobDataMap.GetString("scheduleId"), out var scheduleId))
        {
            throw new JobExecutionException("Quartz job has an invalid schedule ID.");
        }

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // schedule：异步操作返回的 当前计划或计划项。
        var schedule = await db.Schedules.Include(item => item.JoinMapping)
            .SingleOrDefaultAsync(item => item.Id == scheduleId, cancellationToken);
        // runOnce：保存run Once值。
        var runOnce = context.MergedJobDataMap.TryGetValue("runOnce", out var runOnceValue) &&
            runOnceValue is string runOnceFlag &&
            string.Equals(runOnceFlag, "true", StringComparison.Ordinal);
        if (schedule is null || (!schedule.Enabled && !runOnce) || schedule.JoinMapping is null)
        {
            return;
        }

        // scheduledAtUtc：scheduled At Utc UTC 时间。
        var scheduledAtUtc = context.ScheduledFireTimeUtc?.ToUniversalTime() ?? DateTimeOffset.UtcNow;
        // execution：保存execution值。
        var execution = new ScheduleExecution
        {
            ScheduleId = schedule.Id,
            ScheduledAtUtc = scheduledAtUtc,
            Status = "Pending"
        };
        db.ScheduleExecutions.Add(execution);

        // mapping：保存mapping值。
        var mapping = schedule.JoinMapping;
        try
        {
            // 定时任务属于自动执行，不因使能 Join 为低而被拒绝。
            await connectionService.SendDigitalPulseAsync(
                mapping.Id,
                enforceEnableJoin: false,
                cancellationToken);
            execution.Status = "Succeeded";
            // 自动执行不经过 HTTP 审计中间件；每条下发指令单独留痕，便于按教室追溯。
            await TryWriteCommandAuditAsync(schedule, mapping.SendJoinNumber, AuditLogResults.CommandAccepted);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            execution.Status = "Failed";
            execution.Error = exception.Message;
            logger.LogWarning(exception, "Scheduled control {ScheduleId} failed.", schedule.Id);
            await TryWriteCommandAuditAsync(
                schedule,
                mapping.SendJoinNumber,
                AuditLogResults.FromException(exception));
        }
        catch (OperationCanceledException)
        {
            execution.Status = "Cancelled";
            execution.Error = "执行已取消";
            logger.LogInformation("Scheduled control {ScheduleId} was cancelled.", schedule.Id);
        }
        finally
        {
            // 手动触发只额外执行一次，不推进周期任务，也不改变原任务的启停状态。
            execution.CompletedAtUtc = DateTimeOffset.UtcNow;
            if (execution.Status != "Cancelled" && !runOnce && schedule.Kind == ScheduleKind.Once)
            {
                schedule.Enabled = false;
                schedule.NextRunAtUtc = null;
            }
            else if (!runOnce)
            {
                schedule.NextRunAtUtc = WeeklyScheduleCalculator.GetNextOccurrence(
                    execution.CompletedAtUtc.Value,
                    schedule.WeekdayMask,
                    schedule.LocalTime,
                    siteTimeZone.TimeZone);
            }

            // 一次性任务执行后自动停用；执行记录与下次执行时间一并落库。
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>操作记录是旁路留痕：写入失败只记服务端日志，不影响任务执行与状态推进。</summary>
    private async Task TryWriteCommandAuditAsync(ControlSchedule schedule, int sendJoinNumber, int statusCode)
    {
        try
        {
            await auditLogWriter.WriteAsync(
                AuditLogCategories.Schedule,
                ScheduleAudit.FormatCommandAction(sendJoinNumber),
                ScheduleAudit.FormatCommandTarget(schedule),
                "系统",
                statusCode);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to write command audit log for scheduled control {ScheduleId}.",
                schedule.Id);
        }
    }

}
