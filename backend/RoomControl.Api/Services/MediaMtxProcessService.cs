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

    /// <summary>保存所属实例的process状态。</summary>
    private Process? _process;
    /// <summary>保存所属实例的stopping状态。</summary>
    private bool _stopping;

    /// <summary>执行启动Start处理。</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue("Camera:MediaMtx:Enabled", true))
        {
            logger.LogInformation(
                "MediaMTX process management is disabled; external MediaMTX output is not captured by RoomControl.");
            return;
        }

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

    /// <summary>执行停止Stop处理。</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        // process：保存process值。
        var process = _process;
        _process = null;
        if (process is not null)
        {
            StopProcess(process);
        }
        return Task.CompletedTask;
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
    private static string ResolvePath(string? configuredPath, string defaultPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            // defaultPath：default Path文件或目录路径。
            return defaultPath;
        }
        return ResolveUnderBaseDirectory(configuredPath.Trim(), "MediaMTX 路径");
    }

    /// <summary>执行解析或确定Under Base Directory处理。</summary>
    private static string ResolveUnderBaseDirectory(string configured, string label)
    {
        // fullPath：规范化后的完整路径。
        var fullPath = Path.GetFullPath(configured.Trim());
        // baseDirectory：保存base Directory值。
        var baseDirectory = AppContext.BaseDirectory;
        // comparison：保存comparison值。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(fullPath, baseDirectory, comparison))
        {
            throw new InvalidOperationException($"{label}必须位于应用程序目录下，禁止指向上级或其他盘符：{configured}");
        }
        // fullPath：规范化后的完整路径。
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
