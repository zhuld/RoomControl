using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;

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
            logger.LogInformation("MediaMTX process management is disabled.");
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
        var apiUrl = (configuration["Camera:MediaMtxApiUrl"] ?? "http://127.0.0.1:9997").TrimEnd('/');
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
                    logger.LogInformation("MediaMTX Control API is ready.");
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

    private static string ResolvePath(string? configuredPath, string defaultPath) =>
        string.IsNullOrWhiteSpace(configuredPath) ? defaultPath : configuredPath;

    private void OnOutputReceived(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is not null)
        {
            logger.LogInformation("MediaMTX: {Message}", RedactCredentials(eventArgs.Data));
        }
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
            logger.LogError("MediaMTX exited unexpectedly with code {ExitCode}.", process.ExitCode);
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
