using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;

namespace RoomControl.Tray
{
    /// <summary>WMI 查询到的进程标识与完整命令行。</summary>
    internal sealed class ProcessInfo
    {
        public int ProcessId { get; set; }
        public string CommandLine { get; set; } = string.Empty;
    }

    /// <summary>保存独立宿主进程（媒体服务/CIP 网关）的运行状态与日志。</summary>
    internal sealed class CompanionHost
    {
        public CompanionHost(string displayName, string outLogFileName, string errorLogFileName)
        {
            DisplayName = displayName;
            OutLogFileName = outLogFileName;
            ErrorLogFileName = errorLogFileName;
        }

        public string DisplayName { get; }
        public string OutLogFileName { get; }
        public string ErrorLogFileName { get; }
        public StringBuilder RecentError { get; } = new StringBuilder();
        public Process? Process;
        public StreamWriter? StdoutWriter;
        public StreamWriter? StderrWriter;
    }

    /// <summary>按 Windows 命令行规则引用和解析参数。</summary>
    internal static class WindowsCommandLine
    {
        /// <summary>按 Windows 命令行规则为单个参数加引号并转义反斜杠/双引号。</summary>
        public static string Quote(string value)
        {
            var builder = new StringBuilder();
            builder.Append('"');
            var backslashes = 0;
            foreach (var ch in value)
            {
                if (ch == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (ch == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                    continue;
                }

                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }
                builder.Append(ch);
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes * 2);
            }
            builder.Append('"');
            return builder.ToString();
        }

        /// <summary>判断命令行中是否存在与目标路径完全一致的独立参数（忽略大小写与参数引号）。</summary>
        public static bool CommandLineReferencesPath(string commandLine, string path)
        {
            var current = new StringBuilder();
            var inQuotes = false;
            for (var index = 0; index < commandLine.Length; index++)
            {
                var ch = commandLine[index];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (!inQuotes && char.IsWhiteSpace(ch))
                {
                    if (current.Length > 0)
                    {
                        if (string.Equals(current.ToString(), path, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                        current.Clear();
                    }
                    continue;
                }

                current.Append(ch);
            }

            return current.Length > 0 &&
                string.Equals(current.ToString(), path, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>通过 WMI、端口与 taskkill 探测及终止本机进程。</summary>
    internal static class PlatformProcesses
    {
        /// <summary>终止目标进程及其子进程，返回错误信息；成功时返回 null。</summary>
        public static string? TerminateProcessTree(int processId)
        {
            // 调用系统 taskkill /T /F 连同子进程一并终止平台。
            var taskkill = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, TrayConstants.TaskkillFileName),
                Arguments = "/PID " + processId + " /T /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var killer = Process.Start(taskkill))
            {
                if (killer == null)
                {
                    return "无法启动 taskkill。";
                }

                var output = killer.StandardOutput.ReadToEnd() + killer.StandardError.ReadToEnd();
                if (!killer.WaitForExit(10000))
                {
                    return "停止平台超时。";
                }

                if (killer.ExitCode != 0 && IsProcessAlive(processId))
                {
                    return "停止平台失败：" + output.Trim();
                }
            }

            // 给进程退出留出最多 10 秒的宽限期，避免刚结束就立即判定失败。
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && IsProcessAlive(processId))
            {
                Thread.Sleep(200);
            }

            return IsProcessAlive(processId)
                ? "平台进程仍在运行（PID " + processId + "）。"
                : null;
        }

        /// <summary>通过 WMI 查询 Windows 服务路径，判断是否已安装当前 RoomControl API 服务。</summary>
        public static bool IsServiceInstalled(TraySettings settings)
        {
            using (var searcher = new ManagementObjectSearcher("SELECT PathName FROM Win32_Service"))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
                        // 通过服务命令行中是否包含 API 可执行文件或 DLL 路径来识别本应用服务。
                        var path = item["PathName"] as string;
                        if (!string.IsNullOrEmpty(path)
                            && (path.IndexOf(settings.ApiExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0
                                || path.IndexOf(settings.ApiDllPath, StringComparison.OrdinalIgnoreCase) >= 0))
                            return true;
                    }
                }
            }
            return false;
        }

        /// <summary>查找独立媒体服务或 CIP 网关进程。</summary>
        public static ProcessInfo? FindCompanionHostProcess(string dllPath, string displayName, bool throwOnFailure = false)
        {
            var exePath = Path.ChangeExtension(dllPath, ".exe");
            var exeName = Path.GetFileName(exePath);
            foreach (var processName in new[] { TrayConstants.DotnetProcessName, exeName })
            {
                try
                {
                    using (var searcher = new ManagementObjectSearcher(
                        "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = '" + processName + "'"))
                    {
                        searcher.Options.Timeout = TimeSpan.FromSeconds(5);
                        using (var results = searcher.Get())
                        {
                            foreach (ManagementObject item in results)
                            {
                                if (item == null)
                                {
                                    continue;
                                }

                                using (item)
                                {
                                    var commandLine = item["CommandLine"] as string;
                                    if (string.IsNullOrEmpty(commandLine))
                                    {
                                        if (throwOnFailure)
                                            throw new InvalidOperationException("无法读取进程命令行，无法确认平台已停止。");
                                        continue;
                                    }

                                    if (WindowsCommandLine.CommandLineReferencesPath(commandLine!, dllPath)
                                        || WindowsCommandLine.CommandLineReferencesPath(commandLine, exePath))
                                    {
                                        var processId = Convert.ToInt32(item["ProcessId"]);
                                        return new ProcessInfo { ProcessId = processId, CommandLine = commandLine };
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (throwOnFailure)
                        throw new InvalidOperationException("无法确认平台进程已停止。", ex);
                    TrayLog.Warn("查询" + displayName + "进程失败（" + processName + "）：" + ex.Message);
                }
            }

            return null;
        }

        /// <summary>检查本机是否已有 TCP 监听占用指定端口；查询失败时保守返回 false。</summary>
        public static bool IsPortInUse(int port)
        {
            try
            {
                return IPGlobalProperties.GetIPGlobalProperties()
                    .GetActiveTcpListeners()
                    .Any(endpoint => endpoint.Port == port);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>通过 WMI 按命令行匹配正在运行的 API 进程（dotnet 托管或直接可执行文件）。</summary>
        public static ProcessInfo? FindRunningProcess(TraySettings settings, bool throwOnFailure = false)
        {
            var apiDllPath = settings.ApiDllPath;
            var apiExePath = settings.ApiExecutablePath;
            foreach (var processName in new[] { TrayConstants.DotnetProcessName, TrayConstants.ApiExeFileName })
            {
                try
                {
                    using (var searcher = new ManagementObjectSearcher(
                        "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = '" + processName + "'"))
                    {
                        searcher.Options.Timeout = TimeSpan.FromSeconds(5);
                        using (var results = searcher.Get())
                        {
                            foreach (ManagementObject item in results)
                            {
                                if (item == null)
                                {
                                    continue;
                                }

                                using (item)
                                {
                                    var commandLine = item["CommandLine"] as string;
                                    if (string.IsNullOrEmpty(commandLine))
                                    {
                                        if (throwOnFailure)
                                            throw new InvalidOperationException("无法读取进程命令行，无法确认平台已停止。");
                                        continue;
                                    }

                                    // 命令行参数中存在与当前配置完全一致的 API 路径才视为目标进程，避免误杀其他应用。
                                    if (WindowsCommandLine.CommandLineReferencesPath(commandLine!, apiDllPath)
                                        || WindowsCommandLine.CommandLineReferencesPath(commandLine, apiExePath))
                                    {
                                        var processId = Convert.ToInt32(item["ProcessId"]);
                                        return new ProcessInfo { ProcessId = processId, CommandLine = commandLine };
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (throwOnFailure)
                        throw new InvalidOperationException("无法确认平台进程已停止。", ex);
                    TrayLog.Warn("查询进程失败（" + processName + "）：" + ex.Message);
                }
            }

            return null;
        }

        /// <summary>判断指定进程 ID 是否仍在运行；进程不存在或无权访问时返回 false。</summary>
        public static bool IsProcessAlive(int processId)
        {
            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    return !process.HasExited;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>读取进程是否已退出；已释放或异常时按已退出处理。</summary>
        public static bool HasExitedSafely(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
