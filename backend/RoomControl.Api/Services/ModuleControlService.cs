namespace RoomControl.Api.Services;

/// <summary>协调状态页的模块控制：MediaMTX 由本进程托管，其余独立服务委托宿主控制。</summary>
public sealed class ModuleControlService(
    MediaMtxProcessService mediaMtx,
    IModuleHostController hostController)
{
    public async Task<ModuleControlResult> ControlAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        if (moduleId == ServiceModuleIds.MediaMtx)
        {
            return await ControlMediaMtxAsync(action, cancellationToken);
        }

        if (moduleId is ServiceModuleIds.Api or ServiceModuleIds.Media or ServiceModuleIds.ControllerGateway)
        {
            return await hostController.ControlAsync(moduleId, action, cancellationToken);
        }

        throw new KeyNotFoundException($"未找到服务模块「{moduleId}」。");
    }

    private async Task<ModuleControlResult> ControlMediaMtxAsync(
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (action)
            {
                case ModuleControlAction.Start:
                    await mediaMtx.StartManagedAsync(cancellationToken);
                    return new ModuleControlResult(false, "MediaMTX 已启动。");
                case ModuleControlAction.Stop:
                    await mediaMtx.StopManagedAsync(cancellationToken);
                    return new ModuleControlResult(false, "MediaMTX 已停止。");
                case ModuleControlAction.Restart:
                    await mediaMtx.RestartManagedAsync(cancellationToken);
                    return new ModuleControlResult(false, "MediaMTX 已重启。");
                default:
                    throw new ArgumentException($"不支持的模块操作：{action}");
            }
        }
        catch (ConflictException)
        {
            throw;
        }
        catch (Exception exception) when (exception is FileNotFoundException or IOException
            or InvalidOperationException or TimeoutException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            throw new ModuleControlException($"控制 MediaMTX 失败：{exception.Message}", exception);
        }
    }
}
