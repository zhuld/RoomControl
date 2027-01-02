namespace RoomControl.Api.Services;

/// <summary>协调状态页的模块控制：MediaMTX 由本进程托管，其余独立服务委托宿主控制。</summary>
public sealed class ModuleControlService(
    MediaMtxProcessService mediaMtx,
    IModuleHostController hostController)
{
    /// <summary>按模块标识分发控制请求。</summary>
    /// <param name="moduleId">模块标识，见 <see cref="ServiceModuleIds"/>。</param>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>控制结果。</returns>
    /// <remarks>MediaMTX 走进程内进程管理；API、媒体服务与 CIP 网关委托 <see cref="IModuleHostController"/>；未知模块抛 <see cref="KeyNotFoundException"/>。</remarks>
    public async Task<ModuleControlResult> ControlAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        // MediaMTX 由当前进程直接托管，无需托付 Windows 服务或托盘管理器。
        if (moduleId == ServiceModuleIds.MediaMtx)
        {
            return await ControlMediaMtxAsync(action, cancellationToken);
        }

        if (moduleId is ServiceModuleIds.Api or ServiceModuleIds.Media or ServiceModuleIds.ControllerGateway
            or ServiceModuleIds.Realtime or ServiceModuleIds.Scheduler)
        {
            return await hostController.ControlAsync(moduleId, action, cancellationToken);
        }

        throw new KeyNotFoundException($"未找到服务模块「{moduleId}」。");
    }

    /// <summary>执行 MediaMTX 的启动、停止或重启并映射为控制结果。</summary>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>控制结果。</returns>
    /// <remarks>外部实例模式或状态冲突保留 <see cref="ConflictException"/>；其他底层错误包装为 <see cref="ModuleControlException"/>。</remarks>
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
            // 外部实例模式或运行状态冲突保留原始冲突语义，供端点返回 409。
            throw;
        }
        catch (Exception exception) when (exception is FileNotFoundException or IOException
            or InvalidOperationException or TimeoutException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            // 文件缺失、启动超时、权限不足等底层错误统一包装为模块控制异常。
            throw new ModuleControlException($"控制 MediaMTX 失败：{exception.Message}", exception);
        }
    }
}
