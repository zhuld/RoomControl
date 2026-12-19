namespace RoomControl.Api.Services;

public sealed class ScheduleReconciliationService(
    ScheduleService scheduleService,
    ILogger<ScheduleReconciliationService> logger) : BackgroundService
{
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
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
