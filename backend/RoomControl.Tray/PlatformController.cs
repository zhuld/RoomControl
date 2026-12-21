using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;

namespace RoomControl.Tray
{
    internal enum PlatformState
    {
        NotConfigured,
        Stopped,
        Starting,
        Running,
        Unhealthy,
        Error
    }

    internal sealed class PlatformStatus
    {
        public PlatformState State { get; set; }
        public int ProcessId { get; set; }
        public string Message { get; set; } = string.Empty;
        public string MediaMtxStatus { get; set; } = "状态未知";

        public bool IsRunning
        {
            get { return State == PlatformState.Running || State == PlatformState.Unhealthy; }
        }
    }

    internal sealed class PlatformOperationResult
    {
        public bool Success { get; private set; }
        public string Message { get; private set; } = string.Empty;

        public static PlatformOperationResult Ok(string message)
        {
            return new PlatformOperationResult { Success = true, Message = message };
        }

        public static PlatformOperationResult Fail(string message)
        {
            return new PlatformOperationResult { Success = false, Message = message };
        }
    }

    internal sealed class PlatformController : IDisposable
    {
        private static readonly HttpClient HealthClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        private readonly object _syncRoot = new object();
        private readonly StringBuilder _recentError = new StringBuilder();
        private TraySettings _settings;
        private Process? _process;
        private StreamWriter? _stdoutWriter;
        private StreamWriter? _stderrWriter;

        public PlatformController(TraySettings settings)
        {
            _settings = settings.Clone();
        }

        public TraySettings Settings
        {
            get { return _settings.Clone(); }
        }

        public void UpdateSettings(TraySettings settings)
        {
            lock (_syncRoot)
            {
                _settings = settings.Clone();
            }
        }

        public PlatformStatus GetStatus()
        {
            var settings = Settings;
            if (!settings.IsConfigured)
            {
                return new PlatformStatus
                {
                    State = PlatformState.NotConfigured,
                    Message = "尚未配置安装目录"
                };
            }

            var processInfo = FindRunningProcess(settings);
            if (processInfo == null)
            {
                return new PlatformStatus
                {
                    State = PlatformState.Stopped,
                    Message = "平台已停止"
                };
            }

            if (CheckHealth(settings))
            {
                return new PlatformStatus
                {
                    State = PlatformState.Running,
                    ProcessId = processInfo.ProcessId,
                    Message = "平台运行中",
                    MediaMtxStatus = CheckMediaMtx(settings)
                };
            }

            return new PlatformStatus
            {
                State = PlatformState.Unhealthy,
                ProcessId = processInfo.ProcessId,
                Message = "进程存在，但健康检查未通过"
            };
        }

        public PlatformOperationResult Start()
        {
            var settings = Settings;
            var validation = ValidateForStart(settings);
            if (validation != null)
            {
                return PlatformOperationResult.Fail(validation);
            }

            var existing = FindRunningProcess(settings);
            if (existing != null)
            {
                // 安装脚本或开机启动可能刚拉起 API，给它一点时间完成监听和数据库初始化。
                var existingDeadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < existingDeadline)
                {
                    if (CheckHealth(settings))
                    {
                        return PlatformOperationResult.Ok("平台已经在运行。");
                    }

                    Thread.Sleep(500);
                }

                return PlatformOperationResult.Fail("检测到 RoomControl 进程（PID " + existing.ProcessId + "），但健康检查未通过。请先停止后再启动，或查看日志。");
            }

            if (IsPortInUse(settings.Port))
            {
                return PlatformOperationResult.Fail("端口 " + settings.Port + " 已被占用，请更换端口或停止占用该端口的程序。");
            }

            Process process;
            try
            {
                var logDirectory = settings.LogDirectory;
                Directory.CreateDirectory(logDirectory);
                _stdoutWriter = CreateLogWriter(Path.Combine(logDirectory, TrayConstants.ApiOutLogFileName));
                _stderrWriter = CreateLogWriter(Path.Combine(logDirectory, TrayConstants.ApiErrorLogFileName));

                lock (_syncRoot)
                {
                    _recentError.Clear();
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = TrayConstants.DotnetCommand,
                    Arguments = Quote(settings.ApiDllPath) + " --urls " + Quote(settings.ListenUrl),
                    WorkingDirectory = settings.InstallDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                startInfo.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Production";
                startInfo.EnvironmentVariables["DOTNET_ENVIRONMENT"] = "Production";
                startInfo.EnvironmentVariables["ConnectionStrings__RoomControl"] = "Data Source=" + settings.DatabasePath;
                startInfo.EnvironmentVariables["DataProtection__KeysPath"] = Path.Combine(settings.DataDir, "keys");
                startInfo.EnvironmentVariables["Diagnostics__LogDirectory"] = settings.LogDirectory;
                startInfo.EnvironmentVariables["Authentication__AdminUser"] = settings.AdminUser;
                // 托盘不保存管理员密码；已有数据库不会因空密码重置账号。
                startInfo.EnvironmentVariables["Authentication__AdminPassword"] = string.Empty;
                startInfo.EnvironmentVariables["ASPNETCORE_URLS"] = settings.ListenUrl;
                startInfo.EnvironmentVariables["Camera__MediaMtx__ConfigPath"] =
                    Path.Combine(settings.DataDir, "mediamtx.yml");
                if (!string.IsNullOrWhiteSpace(settings.RecordingRoot))
                    startInfo.EnvironmentVariables["RecordingStorage__Root"] = settings.RecordingRoot;

                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                process.OutputDataReceived += OnOutputDataReceived;
                process.ErrorDataReceived += OnErrorDataReceived;
                process.Exited += OnProcessExited;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                TrayLog.Error("启动 RoomControl 失败。", ex);
                DisposeLogWriters();
                return PlatformOperationResult.Fail("启动失败：" + ex.Message);
            }

            lock (_syncRoot)
            {
                _process = process;
            }

            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                bool hasExited;
                try
                {
                    hasExited = process.HasExited;
                }
                catch (Exception)
                {
                    // Exited 事件可能已释放进程对象，此时按已退出处理。
                    hasExited = true;
                }

                if (hasExited)
                {
                    var errorTail = GetRecentError();
                    DisposeLogWriters();
                    lock (_syncRoot)
                    {
                        _process = null;
                    }

                    var detail = string.IsNullOrWhiteSpace(errorTail)
                        ? "请查看日志：" + settings.LogDirectory
                        : "错误信息：" + errorTail;
                    var exitCode = -1;
                    try
                    {
                        exitCode = process.ExitCode;
                    }
                    catch (Exception)
                    {
                        // Exited 事件可能已释放进程对象。
                    }

                    try
                    {
                        process.Dispose();
                    }
                    catch (Exception)
                    {
                        // 忽略重复释放。
                    }

                    return PlatformOperationResult.Fail("平台进程已退出（代码 " + exitCode + "）。" + detail);
                }

                if (CheckHealth(settings))
                {
                    TrayLog.Info("RoomControl 已启动，PID=" + process.Id + "。");
                    return PlatformOperationResult.Ok("平台已启动。");
                }

                Thread.Sleep(500);
            }

            return PlatformOperationResult.Fail("平台启动超时。请查看日志：" + settings.LogDirectory);
        }

        public PlatformOperationResult Stop()
        {
            var settings = Settings;
            var processInfo = FindRunningProcess(settings);
            int? processId = processInfo == null ? (int?)null : processInfo.ProcessId;
            if (!processId.HasValue)
            {
                Process? tracked;
                lock (_syncRoot)
                {
                    tracked = _process;
                }

                if (tracked != null)
                {
                    try
                    {
                        if (!tracked.HasExited)
                        {
                            processId = tracked.Id;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // 进程已退出。
                    }
                }
            }

            if (!processId.HasValue)
            {
                return PlatformOperationResult.Ok("平台当前未运行。");
            }

            try
            {
                var taskkill = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, TrayConstants.TaskkillFileName),
                    Arguments = "/PID " + processId.Value + " /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var killer = Process.Start(taskkill))
                {
                    if (killer == null)
                    {
                        return PlatformOperationResult.Fail("无法启动 taskkill。");
                    }

                    var output = killer.StandardOutput.ReadToEnd() + killer.StandardError.ReadToEnd();
                    if (!killer.WaitForExit(10000))
                    {
                        return PlatformOperationResult.Fail("停止平台超时。");
                    }

                    if (killer.ExitCode != 0 && IsProcessAlive(processId.Value))
                    {
                        return PlatformOperationResult.Fail("停止平台失败：" + output.Trim());
                    }
                }

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && IsProcessAlive(processId.Value))
                {
                    Thread.Sleep(200);
                }

                if (IsProcessAlive(processId.Value))
                {
                    return PlatformOperationResult.Fail("平台进程仍在运行（PID " + processId.Value + "）。");
                }

                TrayLog.Info("RoomControl 已停止，PID=" + processId.Value + "。");
                return PlatformOperationResult.Ok("平台已停止。");
            }
            catch (Exception ex)
            {
                TrayLog.Error("停止 RoomControl 失败。", ex);
                return PlatformOperationResult.Fail("停止失败：" + ex.Message);
            }
        }

        public bool IsServiceInstalled()
        {
            var settings = Settings;
            using (var searcher = new ManagementObjectSearcher("SELECT PathName FROM Win32_Service"))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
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

        public void VerifyStoppedForMigration()
        {
            if (FindRunningProcess(Settings, true) != null)
                throw new InvalidOperationException("平台仍在运行，无法迁移数据。");
        }

        public PlatformOperationResult Restart()
        {
            var stopResult = Stop();
            if (!stopResult.Success)
            {
                return stopResult;
            }

            // 等待监听端口释放，避免刚停止就启动时出现端口占用。
            Thread.Sleep(800);
            return Start();
        }

        public void OpenBrowser()
        {
            var settings = Settings;
            try
            {
                Process.Start(new ProcessStartInfo(settings.BrowserUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                TrayLog.Error("打开管理界面失败。", ex);
            }
        }

        public void OpenLogs()
        {
            var directory = Settings.LogDirectory;
            try
            {
                Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo("explorer.exe", Quote(directory)) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                TrayLog.Error("打开日志目录失败。", ex);
            }
        }

        public void Dispose()
        {
            DisposeLogWriters();
            lock (_syncRoot)
            {
                if (_process != null)
                {
                    _process.OutputDataReceived -= OnOutputDataReceived;
                    _process.ErrorDataReceived -= OnErrorDataReceived;
                    _process.Exited -= OnProcessExited;
                    _process.Dispose();
                    _process = null;
                }
            }
        }

        private static string? ValidateForStart(TraySettings settings)
        {
            if (!settings.IsConfigured)
            {
                return "未找到 RoomControl.Api.dll，请在设置中选择正确的安装目录。";
            }

            if (!Directory.Exists(settings.DataDir))
            {
                try
                {
                    Directory.CreateDirectory(settings.DataDir);
                }
                catch (Exception ex)
                {
                    return "无法创建数据目录：" + ex.Message;
                }
            }

            if (!File.Exists(settings.DatabasePath))
            {
                return "数据库不存在，请先运行安装脚本完成首次启动。数据库路径：" + settings.DatabasePath;
            }

            return null;
        }

        private static bool CheckHealth(TraySettings settings)
        {
            try
            {
                using (var response = HealthClient.GetAsync(settings.LocalHealthUrl + "/health").GetAwaiter().GetResult())
                {
                    return response.IsSuccessStatusCode;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string CheckMediaMtx(TraySettings settings)
        {
            try
            {
                using (var response = HealthClient.GetAsync(settings.LocalHealthUrl + "/health/mediamtx").GetAwaiter().GetResult())
                {
                    if (response.IsSuccessStatusCode) return "运行中";
                    if ((int)response.StatusCode == 503) return "不可用";
                    return "状态未知";
                }
            }
            catch (HttpRequestException)
            {
                return "状态未知";
            }
            catch (OperationCanceledException)
            {
                return "状态未知";
            }
        }

        private static bool IsPortInUse(int port)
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

        private static ProcessInfo? FindRunningProcess(TraySettings settings, bool throwOnFailure = false)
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

                                    if (commandLine!.IndexOf(apiDllPath, StringComparison.OrdinalIgnoreCase) >= 0
                                        || commandLine.IndexOf(apiExePath, StringComparison.OrdinalIgnoreCase) >= 0)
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

        private static bool IsProcessAlive(int processId)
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

        private static StreamWriter CreateLogWriter(string path)
        {
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.AutoFlush = true;
            return writer;
        }

        private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            WriteProcessOutput(_stdoutWriter, e.Data);
        }

        private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            WriteProcessOutput(_stderrWriter, e.Data);
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (_syncRoot)
                {
                    _recentError.AppendLine(e.Data);
                    if (_recentError.Length > 4000)
                    {
                        _recentError.Remove(0, _recentError.Length - 4000);
                    }
                }
            }
        }

        private static void WriteProcessOutput(StreamWriter? writer, string? line)
        {
            if (writer == null || line == null)
            {
                return;
            }

            try
            {
                writer.WriteLine(line);
            }
            catch (Exception)
            {
                // 进程退出时日志写入可能失败，不影响托盘。
            }
        }

        private string GetRecentError()
        {
            lock (_syncRoot)
            {
                return _recentError.ToString().Trim();
            }
        }

        private void OnProcessExited(object? sender, EventArgs e)
        {
            lock (_syncRoot)
            {
                // 忽略旧进程的事件，避免误清理新启动的进程。
                if (sender == null || !ReferenceEquals(sender, _process))
                {
                    return;
                }

                DisposeLogWriters();
                _process.Dispose();
                _process = null;
            }
        }

        private void DisposeLogWriters()
        {
            try
            {
                if (_stdoutWriter != null)
                {
                    _stdoutWriter.Dispose();
                    _stdoutWriter = null;
                }
            }
            catch (Exception)
            {
                // 忽略日志关闭异常。
            }

            try
            {
                if (_stderrWriter != null)
                {
                    _stderrWriter.Dispose();
                    _stderrWriter = null;
                }
            }
            catch (Exception)
            {
                // 忽略日志关闭异常。
            }
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private sealed class ProcessInfo
        {
            public int ProcessId { get; set; }
            public string CommandLine { get; set; } = string.Empty;
        }
    }
}
