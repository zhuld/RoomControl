using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Win32.SafeHandles;

namespace RoomControl.Api.Services;

/// <summary>服务模块标识，与状态接口返回的模块名称保持一致。</summary>
public static class ServiceModuleIds
{
    /// <summary>核心 API 服务模块标识。</summary>
    public const string Api = "api";
    /// <summary>独立媒体服务模块标识。</summary>
    public const string Media = "media";
    /// <summary>CIP 控制器网关模块标识。</summary>
    public const string ControllerGateway = "controller-gateway";
    /// <summary>由媒体宿主托管的 MediaMTX 进程模块标识。</summary>
    public const string MediaMtx = "mediamtx";
}

/// <summary>状态页可下发的模块控制操作。</summary>
public enum ModuleControlAction
{
    /// <summary>启动模块。</summary>
    Start,
    /// <summary>停止模块。</summary>
    Stop,
    /// <summary>重启模块。</summary>
    Restart
}

/// <summary>模块控制结果；Pending 表示操作已受理但服务即将中断，需要稍后重新读取状态。</summary>
/// <param name="Pending">是否属于异步受理且当前进程即将中断的操作。</param>
/// <param name="Message">面向用户的结果说明。</param>
public sealed record ModuleControlResult(bool Pending, string Message);

/// <summary>模块控制执行失败（如外部进程无法启动或服务控制命令失败）。</summary>
/// <param name="message">错误说明。</param>
/// <param name="innerException">导致失败的内部异常。</param>
public sealed class ModuleControlException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>向本机托盘管理器发送控制命令并读取单行响应。</summary>
public interface ITrayCommandClient
{
    /// <summary>向托盘管理器发送单行控制命令并读取单行响应。</summary>
    /// <param name="command">命令文本，如 module 命令。</param>
    /// <param name="timeout">连接、写入与读取的总超时时间。</param>
    /// <param name="cancellationToken">调用方取消令牌。</param>
    /// <returns>托盘管理器返回的单行响应，无响应时为 null。</returns>
    /// <remarks>超时抛出 <see cref="TimeoutException"/>，连接失败等 I/O 异常向上传播。</remarks>
    Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>通过命名管道与托盘管理器通信；连接或等待响应超时抛出 TimeoutException。</summary>
public sealed class TrayCommandClient(
    IConfiguration configuration,
    ILogger<TrayCommandClient> logger) : ITrayCommandClient
{
    /// <summary>托盘管理器默认命名管道名称，可通过 ModuleControl:TrayPipeName 覆盖。</summary>
    public const string DefaultPipeName = "RoomControl.Tray.Activate";

    /// <summary>连接托盘管理器命名管道，发送命令并读取单行响应。</summary>
    /// <param name="command">要发送的单行命令文本。</param>
    /// <param name="timeout">连接、写入与读取共用的总超时时间。</param>
    /// <param name="cancellationToken">调用方取消令牌。</param>
    /// <returns>托盘管理器返回的响应行；连接关闭且无数据时为 null。</returns>
    /// <remarks>内部超时统一转换为 <see cref="TimeoutException"/>，调用方主动取消时抛出 <see cref="OperationCanceledException"/>。</remarks>
    public async Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // 允许配置覆盖默认管道名，去除多余空白。
        var configured = configuration["ModuleControl:TrayPipeName"]?.Trim();
        var pipeName = string.IsNullOrWhiteSpace(configured) ? DefaultPipeName : configured;
        // 连接、写入与读取共用一个链接取消源，由 timeout 控制整体超时。
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutSource.Token);
            // 校验管道服务端确为本机安装目录中的托盘程序，避免低权限进程抢占同名管道伪造响应。
            if (!IsTrustedTrayServer(client))
            {
                throw new IOException("托盘命名管道服务端身份校验失败。");
            }
            // UTF-8 无 BOM 写入单行命令并自动刷新，确保托盘立即收到。
            await using var writer = new StreamWriter(
                client, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync(command.AsMemory(), timeoutSource.Token);
            using var reader = new StreamReader(
                client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
            return await reader.ReadLineAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // 仅将内部超时映射为 TimeoutException；调用方主动取消继续抛出 OperationCanceledException。
            logger.LogDebug(exception, "等待托盘管理器响应超时。");
            throw new TimeoutException("等待托盘管理器响应超时。", exception);
        }
    }

    /// <summary>读取命名管道服务端进程 Id，并校验其为安装目录下的 RoomControl.Tray.exe。</summary>
    private static bool IsTrustedTrayServer(NamedPipeClientStream client)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var serverProcessId) || serverProcessId == 0)
            {
                return false;
            }
            // 集成测试中客户端与服务端位于同一测试宿主进程；真实部署中 API 与托盘是不同进程。
            if (serverProcessId == (uint)Environment.ProcessId)
            {
                return true;
            }
            using var process = Process.GetProcessById((int)serverProcessId);
            var serverPath = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(serverPath))
            {
                return false;
            }
            var expectedPath = Path.Combine(AppContext.BaseDirectory, "RoomControl.Tray.exe");
            // 安装部署中托盘固定与 API 同目录；开发环境无托盘可执行文件时退化为进程名校验。
            return File.Exists(expectedPath)
                ? string.Equals(Path.GetFullPath(serverPath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileName(serverPath), "RoomControl.Tray.exe", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
            or NotSupportedException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>读取命名管道服务端进程 Id（Windows）。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}

/// <summary>控制独立宿主模块或 API 自身：服务模式直接操作 Windows 服务，托盘模式委托托盘管理器。</summary>
public interface IModuleHostController
{
    /// <summary>对指定模块执行启动、停止或重启。</summary>
    /// <param name="moduleId">模块标识，见 <see cref="ServiceModuleIds"/>。</param>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>控制结果；API 自身停止/重启时 Pending 为 true。</returns>
    /// <remarks>模块为进程内模式、状态冲突或外部环境不可用时抛出 <see cref="ConflictException"/>；执行失败抛出 <see cref="ModuleControlException"/>。</remarks>
    Task<ModuleControlResult> ControlAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken);
}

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
                    WindowsServiceControl.ScheduleServiceCommand(serviceName, restart: false);
                    return new ModuleControlResult(true, "API 服务正在停止。");
                }

                if (action == ModuleControlAction.Restart)
                {
                    WindowsServiceControl.ScheduleServiceCommand(serviceName, restart: true);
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
        _ => moduleId
    };
}

/// <summary>通过 sc.exe 控制 Windows 服务并解析 SCM 状态。</summary>
internal static partial class WindowsServiceControl
{
    /// <summary>等待服务状态迁移或稳定的最长时间（30 秒）。</summary>
    private static readonly TimeSpan TransitionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Windows 服务 SCM 状态摘要。</summary>
    internal enum ServiceState
    {
        /// <summary>服务未安装（sc query 返回退出码 1060）。</summary>
        NotInstalled,
        /// <summary>服务已停止（STATE=1）。</summary>
        Stopped,
        /// <summary>服务正在运行（STATE=4）。</summary>
        Running,
        /// <summary>服务处于启动、停止或暂停等过渡状态。</summary>
        Pending
    }

    /// <summary>调用 sc query 查询指定服务并解析当前状态。</summary>
    /// <param name="serviceName">Windows 服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解析后的服务状态。</returns>
    /// <remarks>服务未安装返回 NotInstalled；其他失败或无法解析输出时抛出 <see cref="InvalidOperationException"/>。</remarks>
    public static async Task<ServiceState> QueryStateAsync(string serviceName, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunScAsync(["query", serviceName], cancellationToken);
        return ParseState(exitCode, output);
    }

    /// <summary>解析 sc query 的退出码与输出为服务状态。</summary>
    /// <param name="exitCode">sc.exe 退出码。</param>
    /// <param name="output">标准输出与错误输出合并文本。</param>
    /// <returns>解析后的服务状态。</returns>
    /// <remarks>退出码 1060 表示服务未安装；STATE/状态 行数字 1=Stopped、4=Running，其余为 Pending；无效输出抛 <see cref="InvalidOperationException"/>。</remarks>
    internal static ServiceState ParseState(int exitCode, string output)
    {
        // sc query 退出码 1060 表示指定服务未安装。
        if (exitCode == 1060)
        {
            return ServiceState.NotInstalled;
        }

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"查询 Windows 服务状态失败：{output}");
        }

        // 兼容中英文系统输出，从 STATE/状态 行提取数字状态码。
        var match = StatePattern().Match(output);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var code))
        {
            throw new InvalidOperationException($"无法解析 Windows 服务状态：{output}");
        }

        // SCM 状态码 1=已停止、4=运行中，其余（启动/停止等待）统一归为过渡态。
        return code switch
        {
            1 => ServiceState.Stopped,
            4 => ServiceState.Running,
            _ => ServiceState.Pending
        };
    }

    /// <summary>启动指定 Windows 服务并等待进入 Running 状态。</summary>
    /// <param name="serviceName">Windows 服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 已运行直接返回；处于过渡态时先等待稳定。服务未安装抛 <see cref="InvalidOperationException"/>，
    /// 启动命令失败抛 <see cref="InvalidOperationException"/>，等待超时抛 <see cref="TimeoutException"/>。
    /// </remarks>
    public static async Task StartAsync(string serviceName, CancellationToken cancellationToken)
    {
        // 先读取状态：已运行直接返回，过渡中先等待稳定再决定是否执行 sc start。
        var state = await QueryStateAsync(serviceName, cancellationToken);
        if (state == ServiceState.NotInstalled)
        {
            throw new InvalidOperationException($"未找到 Windows 服务「{serviceName}」。");
        }

        if (state == ServiceState.Pending)
        {
            state = await WaitForStableStateAsync(serviceName, cancellationToken);
        }

        if (state == ServiceState.Running)
        {
            return;
        }

        var (exitCode, output) = await RunScAsync(["start", serviceName], cancellationToken);
        // 1056：ERROR_SERVICE_ALREADY_RUNNING，视为幂等成功。
        if (exitCode != 0 && exitCode != 1056)
        {
            throw new InvalidOperationException($"启动 Windows 服务「{serviceName}」失败：{output}");
        }

        // 等待服务真正进入 Running，而不是仅凭 sc start 返回。
        await WaitForStateAsync(serviceName, ServiceState.Running, cancellationToken);
    }

    /// <summary>停止指定 Windows 服务并等待进入 Stopped 状态。</summary>
    /// <param name="serviceName">Windows 服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 已停止直接返回；处于过渡态时先等待稳定。退出码 1051 表示被其他运行中服务依赖，抛出带部署修复提示的
    /// <see cref="InvalidOperationException"/>；1062（服务未启动）视为幂等成功；等待超时抛 <see cref="TimeoutException"/>。
    /// </remarks>
    public static async Task StopAsync(string serviceName, CancellationToken cancellationToken)
    {
        var state = await QueryStateAsync(serviceName, cancellationToken);
        if (state == ServiceState.NotInstalled)
        {
            throw new InvalidOperationException($"未找到 Windows 服务「{serviceName}」。");
        }

        if (state == ServiceState.Pending)
        {
            state = await WaitForStableStateAsync(serviceName, cancellationToken);
        }

        if (state == ServiceState.Stopped)
        {
            return;
        }

        var (exitCode, output) = await RunScAsync(["stop", serviceName], cancellationToken);
        if (exitCode == 1051)
        {
            // 1051：ERROR_DEPENDENT_SERVICES_RUNNING，旧部署的 SCM 依赖会阻止单独停止模块服务。
            throw new InvalidOperationException(
                $"Windows 服务「{serviceName}」正被其他运行中的服务依赖，无法单独停止；请重新运行部署脚本以移除旧的 SCM 依赖。");
        }
        // 1062：ERROR_SERVICE_NOT_ACTIVE，服务本就未运行，视为幂等成功。
        if (exitCode != 0 && exitCode != 1062)
        {
            throw new InvalidOperationException($"停止 Windows 服务「{serviceName}」失败：{output}");
        }

        await WaitForStateAsync(serviceName, ServiceState.Stopped, cancellationToken);
    }

    /// <summary>依次停止并启动指定 Windows 服务。</summary>
    /// <param name="serviceName">Windows 服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task RestartAsync(string serviceName, CancellationToken cancellationToken)
    {
        await StopAsync(serviceName, cancellationToken);
        await StartAsync(serviceName, cancellationToken);
    }

    /// <summary>延时后在独立进程中执行停止或停止再启动，避免 API 停止后无法继续执行后续步骤。</summary>
    /// <param name="serviceName">要控制的服务名。</param>
    /// <param name="restart">为 true 时停止后重新启动，否则仅停止。</param>
    /// <remarks>仅 Windows 支持；辅助进程通过环境变量接收服务名，避免命令行拼接注入。</remarks>
    public static void ScheduleServiceCommand(string serviceName, bool restart)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("仅 Windows 支持通过服务控制模块。");
        }

        // 优先使用系统目录下的 Windows PowerShell，不存在时回退到 PATH。
        var powershell = Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = File.Exists(powershell) ? powershell : "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory
        };
        // 使用 ArgumentList 逐个传递参数，并隐藏窗口、跳过配置文件与交互提示。
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(restart ? RestartScript : StopScript);
        startInfo.EnvironmentVariables["ROOMCONTROL_MODULE_SERVICE"] = serviceName;
        // 启动后台辅助进程后释放句柄，不等待脚本执行完成。
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 Windows 服务控制辅助进程。");
    }

    /// <summary>轮询查询服务状态，直到达到期望状态或超时。</summary>
    /// <param name="serviceName">Windows 服务名。</param>
    /// <param name="expected">期望状态。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>达到期望状态时的服务状态。</returns>
    /// <remarks>最多等待 <see cref="TransitionTimeout"/>，每 500ms 查询一次；超出抛 <see cref="TimeoutException"/>。</remarks>
    private static async Task<ServiceState> WaitForStateAsync(
        string serviceName,
        ServiceState expected,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TransitionTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var state = await QueryStateAsync(serviceName, cancellationToken);
            if (state == expected)
            {
                return state;
            }

            // 等待期间服务被卸载视为不可恢复错误。
            if (state == ServiceState.NotInstalled)
            {
                throw new InvalidOperationException($"未找到 Windows 服务「{serviceName}」。");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        throw new TimeoutException($"等待 Windows 服务「{serviceName}」达到目标状态超时。");
    }

    /// <summary>轮询查询服务状态，直到离开 Pending 过渡态或超时。</summary>
    /// <param name="serviceName">Windows 服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>稳定后的服务状态。</returns>
    /// <remarks>超时抛 <see cref="TimeoutException"/>。</remarks>
    private static async Task<ServiceState> WaitForStableStateAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TransitionTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var state = await QueryStateAsync(serviceName, cancellationToken);
            if (state != ServiceState.Pending)
            {
                return state;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        throw new TimeoutException($"等待 Windows 服务「{serviceName}」状态稳定超时。");
    }

    /// <summary>启动系统 sc.exe 并传入参数，等待退出后返回退出码与合并输出。</summary>
    /// <param name="arguments">sc.exe 参数列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>sc.exe 退出码与标准输出/错误输出的合并文本。</returns>
    /// <remarks>仅 Windows 支持；参数通过 ArgumentList 传递避免注入；读取与等待退出均受取消令牌控制。</remarks>
    private static async Task<(int ExitCode, string Output)> RunScAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("仅 Windows 支持通过服务控制模块。");
        }

        // 隐藏窗口并重定向输出，避免弹出控制台窗口。
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 sc.exe。");
        // 同时开始读取两个输出流，防止缓冲区写满导致子进程阻塞。
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        // 等待退出后再等待读取任务结束，确保拿到完整输出。
        var output = ((await stdoutTask) + (await stderrTask)).Trim();
        return (process.ExitCode, output);
    }

    /// <summary>匹配中英文 sc query 输出中的状态码。</summary>
    [GeneratedRegex(@"(?:STATE|状态)\s*:\s*(\d+)")]
    private static partial Regex StatePattern();

    /// <summary>后台 PowerShell 脚本：延迟 1.5 秒后调用 sc stop 停止目标服务。</summary>
    private const string StopScript = """
        $name = $env:ROOMCONTROL_MODULE_SERVICE
        Start-Sleep -Milliseconds 1500
        & (Join-Path $env:SystemRoot 'System32\sc.exe') stop $name | Out-Null
        """;

    /// <summary>后台 PowerShell 脚本：延迟 1.5 秒后停止目标服务，等待其停止或服务不存在（最多 45 秒），再启动服务。</summary>
    private const string RestartScript = """
        $name = $env:ROOMCONTROL_MODULE_SERVICE
        Start-Sleep -Milliseconds 1500
        $sc = Join-Path $env:SystemRoot 'System32\sc.exe'
        & $sc stop $name | Out-Null
        $deadline = (Get-Date).AddSeconds(45)
        while ((Get-Date) -lt $deadline) {
            $output = & $sc query $name
            if ($LASTEXITCODE -eq 1060 -or (($output -join [Environment]::NewLine) -match '(?:STATE|状态)\s*:\s*1\b')) { break }
            Start-Sleep -Milliseconds 500
        }
        & $sc start $name | Out-Null
        """;
}
