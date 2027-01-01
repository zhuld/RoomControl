using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace RoomControl.Api.Services;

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
}
