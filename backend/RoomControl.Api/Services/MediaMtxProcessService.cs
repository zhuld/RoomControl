using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>提供Media Mtx Process Service的业务操作与状态协调。</summary>
/// <summary>执行Media Mtx Process Service的具体处理。</summary>
public sealed class MediaMtxProcessService(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    IHostEnvironment environment,
    ILogger<MediaMtxProcessService> logger) : IHostedService
{
    /// <summary>保存用于Startup Timeout的类型级状态。</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    /// <summary>保存用于Rtsp Credentials的类型级状态。</summary>
    private static readonly Regex RtspCredentials = new(
        @"(?i)(rtsps?://)[^/\s@]+@",
        RegexOptions.Compiled);

    /// <summary>串行化进程启动、停止与重启操作。</summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    /// <summary>保存所属实例的process状态。</summary>
    private Process? _process;
    /// <summary>保存所属实例的stopping状态。</summary>
    private bool _stopping;

    /// <summary>指示 MediaMTX 是否由本服务托管启动；关闭进程管理时视为外部实例。</summary>
    public bool IsManaged => configuration.GetValue("Camera:MediaMtx:Enabled", true);

    /// <summary>指示当前托管的 MediaMTX 进程是否仍在运行。</summary>
    public bool IsRunning => IsProcessAlive(_process);

    /// <summary>执行启动Start处理。</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!IsManaged)
        {
            logger.LogInformation(
                "MediaMTX process management is disabled; external MediaMTX output is not captured by RoomControl.");
            return;
        }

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

    /// <summary>启动托管的 MediaMTX 进程；外部实例或已在运行时抛出状态冲突。</summary>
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

            _process?.Dispose();
            _process = null;
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>停止托管的 MediaMTX 进程；外部实例或未运行时抛出状态冲突。</summary>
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

    /// <summary>重启托管的 MediaMTX 进程；未托管时抛出状态冲突。</summary>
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

    /// <summary>执行停止Stop处理。</summary>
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

    private void EnsureManaged()
    {
        if (!IsManaged)
        {
            throw new ConflictException("MediaMTX 当前由外部实例提供，无法由本服务控制。");
        }
    }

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

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        // mediaMtxDirectory：保存media Mtx Directory值。
        var mediaMtxDirectory = Path.Combine(
            environment.IsDevelopment() ? environment.ContentRootPath : AppContext.BaseDirectory,
            "mediamtx");
        // executablePath：executable Path文件或目录路径。
        var executablePath = ResolvePath(
            configuration["Camera:MediaMtx:ExecutablePath"],
            Path.Combine(mediaMtxDirectory, OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx"));
        // configPath：config Path文件或目录路径。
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

        // process：保存process值。
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = $"\"{configPath}\"",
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

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start MediaMTX.");
        }

        _stopping = false;
        _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        logger.LogInformation("Started MediaMTX process (PID {ProcessId}).", process.Id);

        // ready：保存布尔控制状态。
        var ready = false;
        try
        {
            await WaitForControlApiAsync(process, cancellationToken);
            ready = true;
        }
        finally
        {
            if (!ready)
            {
                _stopping = true;
                _process = null;
                StopProcess(process);
            }
        }
    }

    /// <summary>执行Wait For Control Api的具体处理。</summary>
    private async Task WaitForControlApiAsync(Process process, CancellationToken cancellationToken)
    {
        // apiUrl：api Url资源地址。
        var apiUrl = MediaMtxConfiguration.GetApiUrl(configuration);
        // healthUrl：新创建的 health Url资源地址。
        var healthUrl = new Uri($"{apiUrl}/v3/paths/list");
        // httpClient：http Client远程通信客户端。
        using var httpClient = httpClientFactory.CreateClient();
        httpClient.Timeout = TimeSpan.FromSeconds(1);
        // deadline：保存deadline值。
        var deadline = DateTime.UtcNow + StartupTimeout;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"MediaMTX exited during startup with code {process.ExitCode}.");
            }

            try
            {
                // response：异步操作返回的 远端或方法返回的响应对象。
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
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        throw new TimeoutException(
            $"MediaMTX Control API did not become available within {StartupTimeout.TotalSeconds} seconds.");
    }

    /// <summary>执行解析或确定Path处理。</summary>
    private string ResolvePath(string? configuredPath, string defaultPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            // defaultPath：default Path文件或目录路径。
            return defaultPath;
        }
        var fullPath = Path.GetFullPath(configuredPath.Trim());
        if (!LocalPathPolicy.IsAllowed(configuration, fullPath))
        {
            throw new InvalidOperationException(
                $"MediaMTX 路径必须位于应用程序目录或数据目录下，禁止指向上级或其他盘符：{configuredPath}");
        }
        return fullPath;
    }

    /// <summary>处理On Output Received事件并执行相应副作用。</summary>
    private void OnOutputReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            LogOutput(logger, eventArgs.Data);
        }
    }

    /// <summary>执行Log Output的具体处理。</summary>
    internal static void LogOutput(ILogger logger, string message)
    {
        // level：保存level值。
        var level = Regex.IsMatch(message, @"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} ERR ")
            ? LogLevel.Error
            : Regex.IsMatch(message, @"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} WAR ")
                ? LogLevel.Warning
                : LogLevel.Information;
        logger.Log(level, "MediaMTX: {Message}", RedactCredentials(message));
    }

    /// <summary>处理On Error Received事件并执行相应副作用。</summary>
    private void OnErrorReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            logger.LogError("MediaMTX: {Message}", RedactCredentials(eventArgs.Data));
        }
    }

    /// <summary>处理On Process Exited事件并执行相应副作用。</summary>
    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        if (!_stopping && sender is Process process)
        {
            logger.LogError(
                "MediaMTX exited unexpectedly with code {ExitCode}. Its diagnostic output is no longer captured; if another instance serves the Control API, check that instance's logs.",
                process.ExitCode);
        }
    }

    /// <summary>执行Redact Credentials的具体处理。</summary>
    private static string RedactCredentials(string message) =>
        RtspCredentials.Replace(message, "$1[redacted]@");

    /// <summary>执行停止Process处理。</summary>
    private static void StopProcess(Process process)
    {
        if (!process.HasExited)
        {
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
