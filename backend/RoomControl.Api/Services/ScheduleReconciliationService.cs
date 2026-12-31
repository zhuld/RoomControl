namespace RoomControl.Api.Services;

/// <summary>后台定期将数据库中的定时任务与 Quartz 运行时 Job 对账，修复漏同步或残留任务。</summary>
public sealed class ScheduleReconciliationService(
    ScheduleService scheduleService,
    ILogger<ScheduleReconciliationService> logger) : BackgroundService
{
    /// <summary>两次对账之间的轮询间隔。</summary>
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);

    /// <summary>循环执行对账；单轮异常记录后继续，停止信号触发时退出。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 对账返回修复的 Job 数量，仅用于告警提示。
                var repaired = await scheduleService.ReconcileAsync(stoppingToken);
                if (repaired > 0)
                {
                    logger.LogWarning("Reconciled {Count} scheduled Quartz job(s) from database state.", repaired);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            // 单轮对账失败不终止后台服务，等待下一周期重试。
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to reconcile Quartz jobs from database state.");
            }

            try
            {
                await Task.Delay(ReconciliationInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
