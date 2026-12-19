namespace RoomControl.Api.Services;

public sealed class CameraRecordingReconciliationService(
    CameraRecordingService recordings,
    ILogger<CameraRecordingReconciliationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var interrupted = await recordings.ReconcileAsync(stoppingToken);
                if (interrupted > 0)
                    logger.LogWarning("Marked {Count} interrupted camera recording(s) as failed.", interrupted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to reconcile camera recordings.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
