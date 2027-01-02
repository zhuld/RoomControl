using System.ComponentModel;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace RoomControl.Api.Services;

/// <summary>实现状态页对 API、媒体服务与 CIP 网关的启停和重启。</summary>
public sealed class ModuleHostController(
    IConfiguration configuration,
    ITrayCommandClient trayCommandClient,
    ILogger<ModuleHostController> logger) : IModuleHostController
{
    /// <summary>等待托盘管理器响应的总超时（45 秒）。</summary>
    private static readonly TimeSpan TrayTimeout = TimeSpan.FromSeconds(45);

    /// <summary>校验模块模式与操作合法性后，按当前运行方式选择 Windows 服务控制或托盘命令通道。</summary>
    /// <param name="moduleId">模块标识，见 <see cref="ServiceModuleIds"/>。</param>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>控制结果。</returns>
    /// <remarks>
    /// 进程内模式的媒体服务或 CIP 网关不能单独启停；API 的 Start 操作被拒绝。Windows 服务模式下直接操作服务，
    /// 其他模式委托托盘管理器；API 停止/重启在服务模式下由辅助进程异步完成并返回 Pending。
    /// </remarks>
    public async Task<ModuleControlResult> ControlAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        // 进程内媒体服务与 API 同生命周期，不能单独启停。
        if (moduleId == ServiceModuleIds.Media && !MediaHostConfiguration.IsRemote(configuration))
        {
            throw new ConflictException("媒体服务当前为进程内模式，无法单独启停；请使用 API 服务的重启操作。");
        }

        // 进程内 CIP 网关同样随 API 启停。
        if (moduleId == ServiceModuleIds.ControllerGateway &&
            !ControllerGatewayConfiguration.IsRemote(configuration))
        {
            throw new ConflictException("CIP 网关当前为进程内模式，无法单独启停；请使用 API 服务的重启操作。");
        }
        if (moduleId == ServiceModuleIds.Realtime &&
            !RealtimeHostConfiguration.IsRemote(configuration))
        {
            throw new ConflictException("实时状态宿主当前为进程内模式，无法单独启停；请使用 API 服务的重启操作。");
        }
        if (moduleId == ServiceModuleIds.Scheduler &&
            !SchedulerHostConfiguration.IsRemote(configuration))
        {
            throw new ConflictException("定时任务宿主当前为进程内模式，无法单独启停；请使用 API 服务的重启操作。");
        }

        // API 正在处理当前请求，无法通过自身“启动”自己。
        if (moduleId == ServiceModuleIds.Api && action == ModuleControlAction.Start)
        {
            throw new ConflictException("API 服务正在运行，无需启动；停止后请通过托盘管理器或 Windows 服务启动。");
        }

        // Windows 服务模式下直接通过 sc.exe 控制模块服务。
        if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
        {
            return await ControlWindowsServiceAsync(moduleId, action, cancellationToken);
        }

        // 非服务模式（托盘托管）交给托盘管理器执行。
        return await ControlViaTrayAsync(moduleId, action, cancellationToken);
    }

    /// <summary>通过命名管道委托托盘管理器控制模块并解析其响应。</summary>
    /// <param name="moduleId">模块标识。</param>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>托盘返回成功后的控制结果。</returns>
    /// <remarks>
    /// 发送 "module &lt;id&gt; &lt;action&gt;" 命令；busy 前缀映射为 <see cref="ConflictException"/>，
    /// error 或无法识别的响应映射为 <see cref="ModuleControlException"/>，连接失败同样按冲突提示用户通过其他入口操作。
    /// </remarks>
    private async Task<ModuleControlResult> ControlViaTrayAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        // 命令协议使用小写动作名。
        var actionName = action.ToString().ToLowerInvariant();
        string? response;
        try
        {
            response = await trayCommandClient.SendAsync(
                $"module {moduleId} {actionName}", TrayTimeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or InvalidOperationException or Win32Exception)
        {
            logger.LogWarning(exception, "连接托盘管理器失败，无法控制服务模块 {Module}。", moduleId);
            throw new ConflictException(
                "无法连接托盘管理器，且当前不是由 Windows 服务托管；请通过托盘管理器或服务管理器操作。",
                exception);
        }

        // 托盘未返回任何内容视为失败。
        if (string.IsNullOrWhiteSpace(response))
        {
            throw new ModuleControlException("托盘管理器未返回控制结果。");
        }

        // busy 表示模块正在转换状态或存在互斥操作，按冲突返回给调用方稍后重试。
        if (response.StartsWith("busy:", StringComparison.Ordinal))
        {
            throw new ConflictException(response["busy:".Length..].Trim());
        }

        // error 为托盘执行失败，包装为模块控制异常。
        if (response.StartsWith("error:", StringComparison.Ordinal))
        {
            throw new ModuleControlException(response["error:".Length..].Trim());
        }

        // 仅接受 ok 响应，其他格式视为协议错误。
        if (!response.StartsWith("ok:", StringComparison.Ordinal))
        {
            throw new ModuleControlException($"托盘管理器返回了无法识别的结果：{response}");
        }

        // 去掉前缀并去除空白；空消息使用默认成功文案。
        var message = response["ok:".Length..].Trim();
        // API 的停止/重启会中断当前进程，只能标记为待定结果，需稍后查询状态确认。
        var pending = moduleId == ServiceModuleIds.Api &&
            (action is ModuleControlAction.Stop or ModuleControlAction.Restart);
        return new ModuleControlResult(
            pending,
            string.IsNullOrWhiteSpace(message) ? "操作已执行。" : message);
    }

    /// <summary>通过 Windows 服务控制指定模块。</summary>
    /// <param name="moduleId">模块标识。</param>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>控制结果；API 自身停止/重启返回 Pending。</returns>
    /// <remarks>
    /// 服务未安装或底层服务控制失败抛出 <see cref="ModuleControlException"/>，运行状态冲突抛出
    /// <see cref="ConflictException"/>。API 自身的停止/重启不直接执行，而是调度独立 PowerShell 辅助进程延迟操作。
    /// </remarks>
    private async Task<ModuleControlResult> ControlWindowsServiceAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        var serviceName = ResolveServiceName(moduleId);
        var displayName = ModuleDisplayName(moduleId);
        try
        {
            // 先确认服务已安装并读取当前状态，避免盲目执行 sc 命令。
            var state = await WindowsServiceControl.QueryStateAsync(serviceName, cancellationToken);
            if (state == WindowsServiceControl.ServiceState.NotInstalled)
            {
                throw new ModuleControlException($"未找到 Windows 服务「{serviceName}」，无法控制{displayName}。");
            }

            if (moduleId == ServiceModuleIds.Api)
            {
                // API 进程即将停止，由独立辅助进程完成后续停止与启动，本进程只负责返回受理结果。
                if (action == ModuleControlAction.Stop)
                {
                    WindowsServiceLauncher.ScheduleServiceCommand(serviceName, restart: false);
                    return new ModuleControlResult(true, "API 服务正在停止。");
                }

                if (action == ModuleControlAction.Restart)
                {
                    WindowsServiceLauncher.ScheduleServiceCommand(serviceName, restart: true);
                    return new ModuleControlResult(true, "API 服务正在重启。");
                }
            }

            // 其他模块可同步等待 sc 命令及状态迁移完成。
            switch (action)
            {
                case ModuleControlAction.Start:
                    if (state == WindowsServiceControl.ServiceState.Running)
                    {
                        throw new ConflictException($"{displayName}已在运行。");
                    }
                    await WindowsServiceControl.StartAsync(serviceName, cancellationToken);
                    return new ModuleControlResult(false, $"{displayName}已启动。");
                case ModuleControlAction.Stop:
                    if (state == WindowsServiceControl.ServiceState.Stopped)
                    {
                        throw new ConflictException($"{displayName}当前未运行。");
                    }
                    await WindowsServiceControl.StopAsync(serviceName, cancellationToken);
                    return new ModuleControlResult(false, $"{displayName}已停止。");
                case ModuleControlAction.Restart:
                    await WindowsServiceControl.RestartAsync(serviceName, cancellationToken);
                    return new ModuleControlResult(false, $"{displayName}已重启。");
                default:
                    throw new ArgumentException($"不支持的模块操作：{action}");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException
            or Win32Exception or PlatformNotSupportedException)
        {
            logger.LogWarning(exception, "通过 Windows 服务控制 {Module} 失败。", moduleId);
            throw new ModuleControlException($"{displayName}控制失败：{exception.Message}", exception);
        }
    }

    /// <summary>根据模块标识解析 Windows 服务名，支持通过配置覆盖默认值。</summary>
    /// <param name="moduleId">模块标识。</param>
    /// <returns>Windows 服务名称。</returns>
    private string ResolveServiceName(string moduleId) => moduleId switch
    {
        ServiceModuleIds.Api => ResolveSetting("ModuleControl:ApiServiceName", "RoomControl"),
        ServiceModuleIds.Media => ResolveSetting("ModuleControl:MediaServiceName", "RoomControl.Media"),
        ServiceModuleIds.ControllerGateway =>
            ResolveSetting("ModuleControl:GatewayServiceName", "RoomControl.Gateway"),
        ServiceModuleIds.Realtime =>
            ResolveSetting("ModuleControl:RealtimeServiceName", "RoomControl.Realtime"),
        ServiceModuleIds.Scheduler =>
            ResolveSetting("ModuleControl:SchedulerServiceName", "RoomControl.Scheduler"),
        _ => throw new KeyNotFoundException($"未找到服务模块「{moduleId}」。")
    };

    /// <summary>读取配置值并在空白时回退到默认服务名。</summary>
    private string ResolveSetting(string key, string fallback)
    {
        var configured = configuration[key];
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
    }

    /// <summary>返回模块的中文显示名称，用于状态提示与错误消息。</summary>
    private static string ModuleDisplayName(string moduleId) => moduleId switch
    {
        ServiceModuleIds.Api => "API 服务",
        ServiceModuleIds.Media => "媒体服务",
        ServiceModuleIds.ControllerGateway => "CIP 网关",
        ServiceModuleIds.Realtime => "实时状态宿主",
        ServiceModuleIds.Scheduler => "定时任务宿主",
        _ => moduleId
    };
}
