using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>托管本机 MediaMTX 进程的生命周期：启动、通过 Control API 探活、停止/重启，并转发其输出日志。</summary>
/// <remarks>
/// 启动、停止与重启由 <see cref="_lifecycleLock"/> 串行化，避免并发操作竞争进程引用；
/// 关闭 Camera:MediaMtx:Enabled 时视为外部实例，不托管进程，控制操作会以冲突拒绝。
/// </remarks>
public sealed class MediaMtxProcessService(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    IHostEnvironment environment,
    ILogger<MediaMtxProcessService> logger,
    IHostApplicationLifetime? applicationLifetime = null) : IHostedService
{
    /// <summary>启动后等待 MediaMTX Control API 就绪的最长时间（15 秒）。</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    /// <summary>匹配 RTSP(S) 地址中的用户名密码片段，用于日志脱敏。</summary>
    private static readonly Regex RtspCredentials = new(
        @"(?i)(rtsps?://)[^/\s@]+@",
        RegexOptions.Compiled);

    /// <summary>宿主应用生命周期；仅在依赖注入创建时提供，测试直接实例化时为 null 并同步启动。</summary>
    private readonly IHostApplicationLifetime? _applicationLifetime = applicationLifetime;
    /// <summary>串行化进程启动、停止与重启操作。</summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    /// <summary>当前托管的 MediaMTX 进程引用；外部模式或未运行时为 null。</summary>
    private Process? _process;
    /// <summary>是否正在由本服务主动停止进程，用于区分预期退出与异常崩溃日志。</summary>
    private bool _stopping;

    /// <summary>指示 MediaMTX 是否由本服务托管启动；关闭进程管理时视为外部实例。</summary>
    public bool IsManaged => configuration.GetValue("Camera:MediaMtx:Enabled", true);

    /// <summary>指示当前托管的 MediaMTX 进程是否仍在运行。</summary>
    public bool IsRunning => IsProcessAlive(_process);

    /// <summary>宿主启动入口：仅在托管模式下启动 MediaMTX 进程，外部实例模式直接忽略。</summary>
    /// <param name="cancellationToken">启动取消令牌。</param>
    /// <returns>启动流程完成的任务。</returns>
    /// <remarks>
    /// 文件缺失、进程启动失败或 Control API 未就绪时抛出异常，导致宿主启动失败。
    /// 通过依赖注入运行时延迟到宿主开始监听后再启动，避免 MediaMTX 管理接口的鉴权回调依赖尚未启动的 API。
    /// </remarks>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!IsManaged)
        {
            logger.LogInformation(
                "MediaMTX process management is disabled; external MediaMTX output is not captured by RoomControl.");
            return;
        }

        if (_applicationLifetime is not null)
        {
            _applicationLifetime.ApplicationStarted.Register(() =>
                _ = StartAfterApplicationStartedAsync(_applicationLifetime.ApplicationStopping));
            return;
        }

        await StartManagedCoreAsync(cancellationToken);
    }

    /// <summary>在宿主应用开始监听后启动 MediaMTX；失败时记录关键日志并停止宿主。</summary>
    private async Task StartAfterApplicationStartedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await StartManagedCoreAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 宿主在启动完成前退出，无需记录错误。
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "MediaMTX 启动失败，宿主将停止。");
            Environment.ExitCode = 1;
            _applicationLifetime?.StopApplication();
        }
    }

    /// <summary>在生命周期锁内启动托管 MediaMTX 进程并等待 Control API 就绪。</summary>
    private async Task StartManagedCoreAsync(CancellationToken cancellationToken)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>手动启动托管的 MediaMTX 进程。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>进程启动并探活成功后完成的任务。</returns>
    /// <remarks>外部实例模式或进程已在运行时抛出 <see cref="ConflictException"/>。</remarks>
    public async Task StartManagedAsync(CancellationToken cancellationToken)
    {
        EnsureManaged();
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (IsProcessAlive(_process))
            {
                throw new ConflictException("MediaMTX 已在运行。");
            }

            // 清理已退出进程的句柄后再启动新进程。
            _process?.Dispose();
            _process = null;
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>手动停止托管的 MediaMTX 进程。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>进程停止并释放后完成的任务。</returns>
    /// <remarks>外部实例模式或进程未运行时抛出 <see cref="ConflictException"/>；停止后强制结束整个进程树。</remarks>
    public async Task StopManagedAsync(CancellationToken cancellationToken)
    {
        EnsureManaged();
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            var process = _process;
            _process = null;
            if (process is null || !IsProcessAlive(process))
            {
                process?.Dispose();
                throw new ConflictException("MediaMTX 当前未运行。");
            }

            _stopping = true;
            StopProcess(process);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>重启托管的 MediaMTX 进程。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>旧进程停止且新进程探活成功后完成的任务。</returns>
    /// <remarks>外部实例模式抛出 <see cref="ConflictException"/>；旧进程若已异常退出则直接释放句柄后再启动。</remarks>
    public async Task RestartManagedAsync(CancellationToken cancellationToken)
    {
        EnsureManaged();
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            var process = _process;
            _process = null;
            if (process is not null)
            {
                _stopping = true;
                if (IsProcessAlive(process))
                {
                    StopProcess(process);
                }
                else
                {
                    process.Dispose();
                }
            }

            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>宿主停止入口：无条件等待生命周期锁并尝试结束托管进程。</summary>
    /// <param name="cancellationToken">宿主停止取消令牌，此方法获取锁时不使用该令牌以确保完成清理。</param>
    /// <returns>停止清理完成后完成的任务。</returns>
    /// <remarks>停止失败只记录告警，不阻止宿主继续停机。</remarks>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None);
        try
        {
            _stopping = true;
            var process = _process;
            _process = null;
            if (process is not null)
            {
                try
                {
                    StopProcess(process);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "停止 MediaMTX 进程失败。");
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>校验当前处于托管模式；外部实例模式下拒绝控制操作。</summary>
    private void EnsureManaged()
    {
        if (!IsManaged)
        {
            throw new ConflictException("MediaMTX 当前由外部实例提供，无法由本服务控制。");
        }
    }

    /// <summary>判断进程句柄是否仍指向运行中的进程；未启动或已释放时返回 false。</summary>
    private static bool IsProcessAlive(Process? process)
    {
        if (process is null)
        {
            return false;
        }

        try
        {
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>解析路径、启动子进程、开始捕获日志并等待 Control API 就绪。</summary>
    /// <param name="cancellationToken">启动取消令牌。</param>
    /// <returns>探活成功后完成的任务。</returns>
    /// <remarks>可执行文件或配置文件缺失抛 <see cref="FileNotFoundException"/>；探活失败会停止并释放已启动进程。</remarks>
    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        // 开发环境相对内容根目录寻找 mediamtx 目录，发布后使用程序目录。
        var mediaMtxDirectory = Path.Combine(
            environment.IsDevelopment() ? environment.ContentRootPath : AppContext.BaseDirectory,
            "mediamtx");
        // 默认使用 mediamtx 目录下的可执行文件与配置文件，配置覆盖时受本地路径白名单限制。
        var executablePath = ResolvePath(
            configuration["Camera:MediaMtx:ExecutablePath"],
            Path.Combine(mediaMtxDirectory, OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx"));
        var configPath = ResolvePath(
            configuration["Camera:MediaMtx:ConfigPath"],
            Path.Combine(mediaMtxDirectory, "mediamtx.yml"));
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("MediaMTX executable was not found.", executablePath);
        }
        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException("MediaMTX configuration was not found.", configPath);
        }

        // 重定向标准输出/错误并启用事件，便于捕获日志与异常退出通知。
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetDirectoryName(executablePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            EnableRaisingEvents = true
        };
        process.OutputDataReceived += OnOutputReceived;
        process.ErrorDataReceived += OnErrorReceived;
        process.Exited += OnProcessExited;
        // 通过 ArgumentList 逐个传递配置文件路径，避免路径包含引号时拼接出错误参数。
        process.StartInfo.ArgumentList.Add(configPath);

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start MediaMTX.");
        }

        // 先发布进程引用并开始异步读取输出，再等待 Control API 就绪。
        _stopping = false;
        _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        logger.LogInformation("Started MediaMTX process (PID {ProcessId}).", process.Id);

        var ready = false;
        try
        {
            await WaitForControlApiAsync(process, cancellationToken);
            ready = true;
        }
        finally
        {
            // 探活失败时清理进程，避免留下失控子进程。
            if (!ready)
            {
                _stopping = true;
                _process = null;
                StopProcess(process);
            }
        }
    }

    /// <summary>轮询 MediaMTX Control API，直到响应成功、进程退出或启动超时。</summary>
    /// <param name="process">刚启动的托管进程。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Control API 就绪后完成的任务。</returns>
    /// <remarks>
    /// 单次请求超时 1 秒、轮询间隔 250ms，总窗口为 <see cref="StartupTimeout"/>；进程提前退出抛
    /// <see cref="InvalidOperationException"/>，超时抛 <see cref="TimeoutException"/>。若 API 已响应但托管进程已退出，
    /// 记录告警提示可能由其他 MediaMTX 实例提供服务。
    /// </remarks>
    private async Task WaitForControlApiAsync(Process process, CancellationToken cancellationToken)
    {
        var apiUrl = MediaMtxConfiguration.GetApiUrl(configuration);
        // 探活路径使用 Control API 的 paths 列表接口。
        var healthUrl = new Uri($"{apiUrl}/v3/paths/list");
        // 独立短超时客户端，避免单次探活阻塞整个启动流程。
        using var httpClient = httpClientFactory.CreateClient();
        httpClient.Timeout = TimeSpan.FromSeconds(1);
        var deadline = DateTime.UtcNow + StartupTimeout;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 取消或进程提前退出时立即失败，不必等到超时。
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"MediaMTX exited during startup with code {process.ExitCode}.");
            }

            try
            {
                using var response = await httpClient.GetAsync(healthUrl, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    if (process.HasExited)
                    {
                        logger.LogError(
                            "MediaMTX Control API responded, but the process started by RoomControl has exited. Another instance may be serving the API; its logs are not captured by RoomControl.");
                    }
                    else
                    {
                        logger.LogInformation("MediaMTX Control API is ready; managed process PID {ProcessId}.", process.Id);
                    }
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // 端口尚未监听时继续轮询。
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 仅忽略单次请求超时，外部取消继续向上传播。
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        throw new TimeoutException(
            $"MediaMTX Control API did not become available within {StartupTimeout.TotalSeconds} seconds.");
    }

    /// <summary>解析可执行文件或配置文件路径；未配置时返回默认路径，配置路径必须位于本地路径白名单内。</summary>
    /// <param name="configuredPath">配置的路径，可为空。</param>
    /// <param name="defaultPath">未配置时使用的默认路径。</param>
    /// <returns>规范化后的绝对路径。</returns>
    /// <remarks>路径越出应用目录或数据目录时抛出 <see cref="InvalidOperationException"/>。</remarks>
    private string ResolvePath(string? configuredPath, string defaultPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return defaultPath;
        }
        // 先规范化为绝对路径再校验，防止通过 ../ 或相对路径越界。
        var fullPath = Path.GetFullPath(configuredPath.Trim());
        if (!LocalPathPolicy.IsAllowed(configuration, fullPath))
        {
            throw new InvalidOperationException(
                $"MediaMTX 路径必须位于应用程序目录或数据目录下，禁止指向上级或其他盘符：{configuredPath}");
        }
        return fullPath;
    }

    /// <summary>标准输出每行回调；忽略 EOF 的 null 数据行。</summary>
    private void OnOutputReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            LogOutput(logger, eventArgs.Data);
        }
    }

    /// <summary>将单行 MediaMTX 输出按日志级别转发到应用日志，并对 RTSP 凭据脱敏。</summary>
    /// <param name="logger">目标日志记录器。</param>
    /// <param name="message">MediaMTX 原始输出行。</param>
    internal static void LogOutput(ILogger logger, string message)
    {
        // MediaMTX 日志以日期时间开头，紧跟 ERR/WAR 级别标识，其余按 Information 处理。
        var level = Regex.IsMatch(message, @"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} ERR ")
            ? LogLevel.Error
            : Regex.IsMatch(message, @"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} WAR ")
                ? LogLevel.Warning
                : LogLevel.Information;
        logger.Log(level, "MediaMTX: {Message}", RedactCredentials(message));
    }

    /// <summary>标准错误每行回调：按 Error 级别记录并脱敏 RTSP 凭据。</summary>
    private void OnErrorReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            logger.LogError("MediaMTX: {Message}", RedactCredentials(eventArgs.Data));
        }
    }

    /// <summary>进程退出回调：仅在非主动停止时记录异常退出错误日志。</summary>
    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        if (!_stopping && sender is Process process)
        {
            logger.LogError(
                "MediaMTX exited unexpectedly with code {ExitCode}. Its diagnostic output is no longer captured; if another instance serves the Control API, check that instance's logs.",
                process.ExitCode);
        }
    }

    /// <summary>将日志文本中 RTSP(S) URL 的用户名密码替换为占位符。</summary>
    /// <param name="message">原始日志文本。</param>
    /// <returns>脱敏后的日志文本。</returns>
    internal static string RedactCredentials(string? message) =>
        string.IsNullOrEmpty(message) ? string.Empty : RtspCredentials.Replace(message, "$1[redacted]@");

    /// <summary>结束 MediaMTX 进程树并等待退出，超时后释放句柄并抛出异常。</summary>
    /// <param name="process">要停止的进程。</param>
    /// <remarks>最多等待 5 秒；超时抛出 <see cref="TimeoutException"/>。</remarks>
    private static void StopProcess(Process process)
    {
        if (!process.HasExited)
        {
            // 强制结束整个进程树，确保其派生的子进程一并退出。
            process.Kill(entireProcessTree: true);
        }

        if (!process.WaitForExit(5000))
        {
            process.Dispose();
            throw new TimeoutException("MediaMTX did not exit after being stopped.");
        }

        process.Dispose();
    }
}
