namespace RoomControl.Api.Services;

/// <summary>提供Schedule Reconciliation Service的业务操作与状态协调。</summary>
/// <summary>执行Schedule Reconciliation Service的具体处理。</summary>
public sealed class ScheduleReconciliationService(
    ScheduleService scheduleService,
    ILogger<ScheduleReconciliationService> logger) : BackgroundService
{
    /// <summary>保存用于Reconciliation Interval的类型级状态。</summary>
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);

    /// <summary>执行执行Execute处理。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // repaired：保存repaired值。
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
            // exception：当前捕获并用于诊断的异常对象。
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
