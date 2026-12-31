using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// Quartz 执行入口：向定时任务的数字控制点发送脉冲，记录执行结果与操作日志，
/// 并推进周期任务的下次执行时间或停用一次性任务。
/// </summary>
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
    /// <summary>执行一次定时控制：发送脉冲并写入执行记录；取消操作不记为失败，但同样不推进下次计划。</summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        // 从 Job 数据中读取稳定 ID，再以数据库当前状态为准决定是否执行。
        if (!Guid.TryParse(context.MergedJobDataMap.GetString("scheduleId"), out var scheduleId))
        {
            throw new JobExecutionException("Quartz job has an invalid schedule ID.");
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedule = await db.Schedules.Include(item => item.JoinMapping)
            .SingleOrDefaultAsync(item => item.Id == scheduleId, cancellationToken);
        // runOnce 标记来自“立即执行”手动触发，此时即使任务已暂停或完成也要执行一次。
        var runOnce = context.MergedJobDataMap.TryGetValue("runOnce", out var runOnceValue) &&
            runOnceValue is string runOnceFlag &&
            string.Equals(runOnceFlag, "true", StringComparison.Ordinal);
        if (schedule is null || (!schedule.Enabled && !runOnce) || schedule.JoinMapping is null)
        {
            return;
        }

        // 计划触发时间优先取自 Quartz 的计划时间，手动触发时回退当前 UTC 时间。
        var scheduledAtUtc = context.ScheduledFireTimeUtc?.ToUniversalTime() ?? DateTimeOffset.UtcNow;
        var execution = new ScheduleExecution
        {
            ScheduleId = schedule.Id,
            ScheduledAtUtc = scheduledAtUtc,
            Status = "Pending"
        };
        db.ScheduleExecutions.Add(execution);

        // 任务执行期间 JoinMapping 已在 Include 中加载，直接使用当前映射的 Join 号。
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
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to write command audit log for scheduled control {ScheduleId}.",
                schedule.Id);
        }
    }

}
