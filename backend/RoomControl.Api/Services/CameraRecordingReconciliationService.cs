namespace RoomControl.Api.Services;

/// <summary>提供Camera Recording Reconciliation Service的业务操作与状态协调。</summary>
/// <summary>执行Camera Recording Reconciliation Service的具体处理。</summary>
public sealed class CameraRecordingReconciliationService(
    CameraRecordingService recordings,
    ILogger<CameraRecordingReconciliationService> logger) : BackgroundService
{
    /// <summary>执行执行Execute处理。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // interrupted：保存interrupted值。
                var interrupted = await recordings.ReconcileAsync(stoppingToken);
                if (interrupted > 0)
                    logger.LogWarning("Marked {Count} interrupted camera recording(s) as failed.", interrupted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            // exception：当前捕获并用于诊断的异常对象。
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
