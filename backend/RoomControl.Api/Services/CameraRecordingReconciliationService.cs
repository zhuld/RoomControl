namespace RoomControl.Api.Services;

/// <summary>
/// 后台循环对账录像状态：把数据库中仍标记为录制中、但 MediaMTX 已无对应录制的会话标记为失败并扫描残留片段，
/// 覆盖进程异常重启或 MediaMTX 侧配置丢失的情况。
/// </summary>
public sealed class CameraRecordingReconciliationService(
    /// <summary>录像服务。</summary>
    IMediaService recordings,
    /// <summary>日志记录器。</summary>
    ILogger<CameraRecordingReconciliationService> logger) : BackgroundService
{
    /// <summary>后台循环：启动后立即对账一次，之后每 30 秒对账一次；取消时退出，单次失败只记日志。</summary>
    /// <param name="stoppingToken">主机停止令牌。</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 返回本次被纠偏为 Failed 的会话数量。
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

            // 固定 30 秒轮询间隔；对账失败也不会影响下一轮。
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
