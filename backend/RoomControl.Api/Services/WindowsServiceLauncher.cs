using System.Diagnostics;

namespace RoomControl.Api.Services;

/// <summary>在独立后台进程中延迟执行停止/重启服务，避免 API 停止后无法继续执行后续步骤。</summary>
internal static class WindowsServiceLauncher
{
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
