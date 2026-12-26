using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

public sealed class MediaMtxProcessService(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    IHostEnvironment environment,
    ILogger<MediaMtxProcessService> logger) : IHostedService
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly Regex RtspCredentials = new(
        @"(?i)(rtsps?://)[^/\s@]+@",
        RegexOptions.Compiled);

    private Process? _process;
    private bool _stopping;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue("Camera:MediaMtx:Enabled", true))
        {
            logger.LogInformation(
                "MediaMTX process management is disabled; external MediaMTX output is not captured by RoomControl.");
            return;
        }

        var mediaMtxDirectory = Path.Combine(
            environment.IsDevelopment() ? environment.ContentRootPath : AppContext.BaseDirectory,
            "mediamtx");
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

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        var process = _process;
        _process = null;
        if (process is not null)
        {
            StopProcess(process);
        }
        return Task.CompletedTask;
    }

    private async Task WaitForControlApiAsync(Process process, CancellationToken cancellationToken)
    {
        var apiUrl = MediaMtxConfiguration.GetApiUrl(configuration);
        var healthUrl = new Uri($"{apiUrl}/v3/paths/list");
        using var httpClient = httpClientFactory.CreateClient();
        httpClient.Timeout = TimeSpan.FromSeconds(1);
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

    private static string ResolvePath(string? configuredPath, string defaultPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return defaultPath;
        }
        return ResolveUnderBaseDirectory(configuredPath.Trim(), "MediaMTX 路径");
    }

    private static string ResolveUnderBaseDirectory(string configured, string label)
    {
        var fullPath = Path.GetFullPath(configured.Trim());
        var baseDirectory = AppContext.BaseDirectory;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(fullPath, baseDirectory, comparison))
        {
            throw new InvalidOperationException($"{label}必须位于应用程序目录下，禁止指向上级或其他盘符：{configured}");
        }
        return fullPath;
    }

    private void OnOutputReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            LogOutput(logger, eventArgs.Data);
        }
    }

    internal static void LogOutput(ILogger logger, string message)
    {
        var level = Regex.IsMatch(message, @"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} ERR ")
            ? LogLevel.Error
            : Regex.IsMatch(message, @"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} WAR ")
                ? LogLevel.Warning
                : LogLevel.Information;
        logger.Log(level, "MediaMTX: {Message}", RedactCredentials(message));
    }

    private void OnErrorReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            logger.LogError("MediaMTX: {Message}", RedactCredentials(eventArgs.Data));
        }
    }

    private void OnProcessExited(object? sender, EventArgs eventArgs)
    {
        if (!_stopping && sender is Process process)
        {
            logger.LogError(
                "MediaMTX exited unexpectedly with code {ExitCode}. Its diagnostic output is no longer captured; if another instance serves the Control API, check that instance's logs.",
                process.ExitCode);
        }
    }

    private static string RedactCredentials(string message) =>
        RtspCredentials.Replace(message, "$1[redacted]@");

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
