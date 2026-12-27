using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace RoomControl.Api.Services;

/// <summary>服务模块标识，与状态接口返回的模块名称保持一致。</summary>
public static class ServiceModuleIds
{
    public const string Api = "api";
    public const string Media = "media";
    public const string ControllerGateway = "controller-gateway";
    public const string MediaMtx = "mediamtx";
}

/// <summary>状态页可下发的模块控制操作。</summary>
public enum ModuleControlAction
{
    Start,
    Stop,
    Restart
}

/// <summary>模块控制结果；Pending 表示操作已受理但服务即将中断，需要稍后重新读取状态。</summary>
public sealed record ModuleControlResult(bool Pending, string Message);

/// <summary>模块控制执行失败（如外部进程无法启动或服务控制命令失败）。</summary>
public sealed class ModuleControlException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>向本机托盘管理器发送控制命令并读取单行响应。</summary>
public interface ITrayCommandClient
{
    Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>通过命名管道与托盘管理器通信；连接超时抛出 TimeoutException。</summary>
public sealed class TrayCommandClient(
    IConfiguration configuration,
    ILogger<TrayCommandClient> logger) : ITrayCommandClient
{
    public const string DefaultPipeName = "RoomControl.Tray.Activate";

    public async Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var configured = configuration["ModuleControl:TrayPipeName"]?.Trim();
        var pipeName = string.IsNullOrWhiteSpace(configured) ? DefaultPipeName : configured;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutSource.Token);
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
            logger.LogDebug(exception, "等待托盘管理器响应超时。");
            throw new TimeoutException("等待托盘管理器响应超时。", exception);
        }
    }
}

/// <summary>控制独立宿主模块或 API 自身：服务模式直接操作 Windows 服务，托盘模式委托托盘管理器。</summary>
public interface IModuleHostController
{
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
    private static readonly TimeSpan TrayTimeout = TimeSpan.FromSeconds(45);

    public async Task<ModuleControlResult> ControlAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        if (moduleId == ServiceModuleIds.Media && !MediaHostConfiguration.IsRemote(configuration))
        {
            throw new ConflictException("媒体服务当前为进程内模式，无法单独启停；请使用 API 服务的重启操作。");
        }

        if (moduleId == ServiceModuleIds.ControllerGateway &&
            !ControllerGatewayConfiguration.IsRemote(configuration))
        {
            throw new ConflictException("CIP 网关当前为进程内模式，无法单独启停；请使用 API 服务的重启操作。");
        }

        if (moduleId == ServiceModuleIds.Api && action == ModuleControlAction.Start)
        {
            throw new ConflictException("API 服务正在运行，无需启动；停止后请通过托盘管理器或 Windows 服务启动。");
        }

        if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
        {
            return await ControlWindowsServiceAsync(moduleId, action, cancellationToken);
        }

        return await ControlViaTrayAsync(moduleId, action, cancellationToken);
    }

    private async Task<ModuleControlResult> ControlViaTrayAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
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

        if (string.IsNullOrWhiteSpace(response))
        {
            throw new ModuleControlException("托盘管理器未返回控制结果。");
        }

        if (response.StartsWith("busy:", StringComparison.Ordinal))
        {
            throw new ConflictException(response["busy:".Length..].Trim());
        }

        if (response.StartsWith("error:", StringComparison.Ordinal))
        {
            throw new ModuleControlException(response["error:".Length..].Trim());
        }

        if (!response.StartsWith("ok:", StringComparison.Ordinal))
        {
            throw new ModuleControlException($"托盘管理器返回了无法识别的结果：{response}");
        }

        var message = response["ok:".Length..].Trim();
        var pending = moduleId == ServiceModuleIds.Api &&
            (action is ModuleControlAction.Stop or ModuleControlAction.Restart);
        return new ModuleControlResult(
            pending,
            string.IsNullOrWhiteSpace(message) ? "操作已执行。" : message);
    }

    private async Task<ModuleControlResult> ControlWindowsServiceAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken)
    {
        var serviceName = ResolveServiceName(moduleId);
        var displayName = ModuleDisplayName(moduleId);
        try
        {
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

    private string ResolveServiceName(string moduleId) => moduleId switch
    {
        ServiceModuleIds.Api => ResolveSetting("ModuleControl:ApiServiceName", "RoomControl"),
        ServiceModuleIds.Media => ResolveSetting("ModuleControl:MediaServiceName", "RoomControl.Media"),
        ServiceModuleIds.ControllerGateway =>
            ResolveSetting("ModuleControl:GatewayServiceName", "RoomControl.Gateway"),
        _ => throw new KeyNotFoundException($"未找到服务模块「{moduleId}」。")
    };

    private string ResolveSetting(string key, string fallback)
    {
        var configured = configuration[key];
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
    }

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
    private static readonly TimeSpan TransitionTimeout = TimeSpan.FromSeconds(30);

    internal enum ServiceState
    {
        NotInstalled,
        Stopped,
        Running,
        Pending
    }

    public static async Task<ServiceState> QueryStateAsync(string serviceName, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunScAsync(["query", serviceName], cancellationToken);
        return ParseState(exitCode, output);
    }

    internal static ServiceState ParseState(int exitCode, string output)
    {
        if (exitCode == 1060)
        {
            return ServiceState.NotInstalled;
        }

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"查询 Windows 服务状态失败：{output}");
        }

        var match = StatePattern().Match(output);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var code))
        {
            throw new InvalidOperationException($"无法解析 Windows 服务状态：{output}");
        }

        return code switch
        {
            1 => ServiceState.Stopped,
            4 => ServiceState.Running,
            _ => ServiceState.Pending
        };
    }

    public static async Task StartAsync(string serviceName, CancellationToken cancellationToken)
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

        if (state == ServiceState.Running)
        {
            return;
        }

        var (exitCode, output) = await RunScAsync(["start", serviceName], cancellationToken);
        if (exitCode != 0 && exitCode != 1056)
        {
            throw new InvalidOperationException($"启动 Windows 服务「{serviceName}」失败：{output}");
        }

        await WaitForStateAsync(serviceName, ServiceState.Running, cancellationToken);
    }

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
        if (exitCode != 0 && exitCode != 1062)
        {
            throw new InvalidOperationException($"停止 Windows 服务「{serviceName}」失败：{output}");
        }

        await WaitForStateAsync(serviceName, ServiceState.Stopped, cancellationToken);
    }

    public static async Task RestartAsync(string serviceName, CancellationToken cancellationToken)
    {
        await StopAsync(serviceName, cancellationToken);
        await StartAsync(serviceName, cancellationToken);
    }

    /// <summary>延时后在独立进程中执行停止或停止再启动，避免 API 停止后无法继续执行后续步骤。</summary>
    public static void ScheduleServiceCommand(string serviceName, bool restart)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("仅 Windows 支持通过服务控制模块。");
        }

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
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(restart ? RestartScript : StopScript);
        startInfo.EnvironmentVariables["ROOMCONTROL_MODULE_SERVICE"] = serviceName;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 Windows 服务控制辅助进程。");
    }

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

            if (state == ServiceState.NotInstalled)
            {
                throw new InvalidOperationException($"未找到 Windows 服务「{serviceName}」。");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        throw new TimeoutException($"等待 Windows 服务「{serviceName}」达到目标状态超时。");
    }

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

    private static async Task<(int ExitCode, string Output)> RunScAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("仅 Windows 支持通过服务控制模块。");
        }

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
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = ((await stdoutTask) + (await stderrTask)).Trim();
        return (process.ExitCode, output);
    }

    [GeneratedRegex(@"(?:STATE|状态)\s*:\s*(\d+)")]
    private static partial Regex StatePattern();

    private const string StopScript = """
        $name = $env:ROOMCONTROL_MODULE_SERVICE
        Start-Sleep -Milliseconds 1500
        & (Join-Path $env:SystemRoot 'System32\sc.exe') stop $name | Out-Null
        """;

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
