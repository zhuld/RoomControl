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
    /// <summary>表示Platform State相关的数据和职责。</summary>
    internal enum PlatformState
    {
        NotConfigured,
        Stopped,
        Starting,
        Running,
        Unhealthy,
        Error
    }

    /// <summary>表示Platform Status相关的数据和职责。</summary>
    internal sealed class PlatformStatus
    {
        /// <summary>获取或设置State的当前值。</summary>
        public PlatformState State { get; set; }
        /// <summary>获取或设置ProcessId的当前值。</summary>
        public int ProcessId { get; set; }
        /// <summary>获取或设置Message的当前值。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>获取或设置MediaMtxStatus的当前值。</summary>
        public string MediaMtxStatus { get; set; } = "状态未知";

        public bool IsRunning
        {
            get { return State == PlatformState.Running || State == PlatformState.Unhealthy; }
        }
    }

    /// <summary>表示Platform Operation Result相关的数据和职责。</summary>
    internal sealed class PlatformOperationResult
    {
        /// <summary>获取或设置Success的当前值。</summary>
        public bool Success { get; private set; }
        /// <summary>获取或设置Message的当前值。</summary>
        public string Message { get; private set; } = string.Empty;

        /// <summary>构造表示操作成功的响应。</summary>
        public static PlatformOperationResult Ok(string message)
        {
            return new PlatformOperationResult { Success = true, Message = message };
        }

        /// <summary>构造表示操作失败的响应。</summary>
        public static PlatformOperationResult Fail(string message)
        {
            return new PlatformOperationResult { Success = false, Message = message };
        }
    }

    /// <summary>表示Platform Controller相关的数据和职责。</summary>
    internal sealed class PlatformController : IDisposable
    {
        /// <summary>保存用于Health Client的类型级状态。</summary>
        private static readonly HttpClient HealthClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        /// <summary>保存所属实例的sync Root状态。</summary>
        private readonly object _syncRoot = new object();
        /// <summary>保存所属实例的recent Error状态。</summary>
        private readonly StringBuilder _recentError = new StringBuilder();
        /// <summary>保存独立媒体服务最近错误输出。</summary>
        private readonly StringBuilder _mediaHostRecentError = new StringBuilder();
        /// <summary>保存所属实例的settings状态。</summary>
        private TraySettings _settings;
        /// <summary>保存所属实例的process状态。</summary>
        private Process? _process;
        /// <summary>保存独立媒体服务进程。</summary>
        private Process? _mediaHostProcess;
        /// <summary>保存所属实例的stdout Writer状态。</summary>
        private StreamWriter? _stdoutWriter;
        /// <summary>保存所属实例的stderr Writer状态。</summary>
        private StreamWriter? _stderrWriter;
        /// <summary>保存独立媒体服务的标准输出日志写入器。</summary>
        private StreamWriter? _mediaHostStdoutWriter;
        /// <summary>保存独立媒体服务的标准错误日志写入器。</summary>
        private StreamWriter? _mediaHostStderrWriter;

        /// <summary>执行Platform Controller的具体处理。</summary>
        public PlatformController(TraySettings settings)
        {
            _settings = settings.Clone();
        }

        public TraySettings Settings
        {
            get { return _settings.Clone(); }
        }

        /// <summary>更新Settings。</summary>
        public void UpdateSettings(TraySettings settings)
        {
            lock (_syncRoot)
            {
                _settings = settings.Clone();
            }
        }

        /// <summary>获取Status。</summary>
        public PlatformStatus GetStatus()
        {
            // settings：当前加载或待保存的设置。
            var settings = Settings;
            if (!settings.IsConfigured)
            {
                return new PlatformStatus
                {
                    State = PlatformState.NotConfigured,
                    Message = "尚未配置安装目录"
                };
            }

            // processInfo：保存process Info值。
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
                if (settings.UsesRemoteMediaHost && !CheckMediaHostHealth(settings))
                {
                    return new PlatformStatus
                    {
                        State = PlatformState.Unhealthy,
                        ProcessId = processInfo.ProcessId,
                        Message = "API 运行中，但独立媒体服务未运行",
                        MediaMtxStatus = CheckMediaMtx(settings)
                    };
                }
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

        /// <summary>执行启动Start处理。</summary>
        public PlatformOperationResult Start()
        {
            // settings：当前加载或待保存的设置。
            var settings = Settings;
            // validation：保存validation值。
            var validation = ValidateForStart(settings);
            if (validation != null)
            {
                return PlatformOperationResult.Fail(validation);
            }

            // existing：保存existing值。
            var existing = FindRunningProcess(settings);
            if (existing != null)
            {
                // 安装脚本或开机启动可能刚拉起 API，给它一点时间完成监听和数据库初始化。
                var existingDeadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < existingDeadline)
                {
                    if (CheckHealth(settings))
                    {
                        if (settings.UsesRemoteMediaHost && !CheckMediaHostHealth(settings))
                        {
                            var mediaStartError = EnsureMediaHostStarted(settings);
                            if (mediaStartError != null)
                            {
                                return PlatformOperationResult.Fail(mediaStartError);
                            }
                        }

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

            if (settings.UsesRemoteMediaHost)
            {
                // 先启动独立媒体服务并等待存活检查，避免 API 启动阶段访问媒体数据失败。
                var mediaHostError = EnsureMediaHostStarted(settings);
                if (mediaHostError != null)
                {
                    return PlatformOperationResult.Fail(mediaHostError);
                }
            }

            // process：保存process值。
            Process process;
            try
            {
                // logDirectory：保存log Directory值。
                var logDirectory = settings.LogDirectory;
                Directory.CreateDirectory(logDirectory);
                _stdoutWriter = CreateLogWriter(Path.Combine(logDirectory, TrayConstants.ApiOutLogFileName));
                _stderrWriter = CreateLogWriter(Path.Combine(logDirectory, TrayConstants.ApiErrorLogFileName));

                lock (_syncRoot)
                {
                    _recentError.Clear();
                }

                // startInfo：保存start Info值。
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
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("启动 RoomControl 失败。", ex);
                DisposeLogWriters();
                if (settings.UsesRemoteMediaHost)
                {
                    StopMediaHostIfRunning(settings);
                }
                return PlatformOperationResult.Fail("启动失败：" + ex.Message);
            }

            lock (_syncRoot)
            {
                _process = process;
            }

            // deadline：保存deadline值。
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                // hasExited：保存has Exited值。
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
                    // errorTail：保存error Tail值。
                    var errorTail = GetRecentError();
                    DisposeLogWriters();
                    lock (_syncRoot)
                    {
                        _process = null;
                    }

                    if (settings.UsesRemoteMediaHost)
                    {
                        StopMediaHostIfRunning(settings);
                    }

                    // detail：保存detail值。
                    var detail = string.IsNullOrWhiteSpace(errorTail)
                        ? "请查看日志：" + settings.LogDirectory
                        : "错误信息：" + errorTail;
                    // exitCode：保存exit Code值。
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

        /// <summary>执行停止Stop处理。</summary>
        public PlatformOperationResult Stop()
        {
            // settings：当前加载或待保存的设置。
            var settings = Settings;
            // processInfo：保存process Info值。
            var processInfo = FindRunningProcess(settings);
            // processId：process Id唯一标识。
            int? processId = processInfo == null ? (int?)null : processInfo.ProcessId;
            if (!processId.HasValue)
            {
                // tracked：保存tracked值。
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

            // mediaHostInfo：独立媒体服务进程；进程内模式或服务托管时为空。
            var mediaHostInfo = settings.UsesRemoteMediaHost ? FindMediaHostProcess(settings) : null;
            Process? trackedMediaHost;
            lock (_syncRoot)
            {
                trackedMediaHost = _mediaHostProcess;
            }
            if (mediaHostInfo == null && trackedMediaHost != null)
            {
                try
                {
                    if (!trackedMediaHost.HasExited)
                    {
                        mediaHostInfo = new ProcessInfo { ProcessId = trackedMediaHost.Id };
                    }
                }
                catch (InvalidOperationException)
                {
                    // 媒体服务进程已退出。
                }
            }

            if (!processId.HasValue && mediaHostInfo == null)
            {
                return PlatformOperationResult.Ok("平台当前未运行。");
            }

            try
            {
                if (processId.HasValue)
                {
                    var apiError = TerminateProcessTree(processId.Value);
                    if (apiError != null)
                    {
                        return PlatformOperationResult.Fail(apiError);
                    }
                    TrayLog.Info("RoomControl 已停止，PID=" + processId.Value + "。");
                }

                if (mediaHostInfo != null)
                {
                    var mediaError = TerminateProcessTree(mediaHostInfo.ProcessId);
                    if (mediaError != null)
                    {
                        return PlatformOperationResult.Fail(mediaError);
                    }
                    TrayLog.Info("RoomControl 媒体服务已停止，PID=" + mediaHostInfo.ProcessId + "。");
                }

                return PlatformOperationResult.Ok("平台已停止。");
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("停止 RoomControl 失败。", ex);
                return PlatformOperationResult.Fail("停止失败：" + ex.Message);
            }
        }

        /// <summary>终止目标进程及其子进程，返回错误信息；成功时返回 null。</summary>
        private static string? TerminateProcessTree(int processId)
        {
            // taskkill：保存taskkill值。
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

                // output：保存output值。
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

            // deadline：保存deadline值。
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && IsProcessAlive(processId))
            {
                Thread.Sleep(200);
            }

            return IsProcessAlive(processId)
                ? "平台进程仍在运行（PID " + processId + "）。"
                : null;
        }

        /// <summary>判断是否满足Is Service Installed条件。</summary>
        public bool IsServiceInstalled()
        {
            // settings：当前加载或待保存的设置。
            var settings = Settings;
            using (var searcher = new ManagementObjectSearcher("SELECT PathName FROM Win32_Service"))
            using (var results = searcher.Get())
            {
                // item：当前循环迭代出的元素。
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
                        // path：文件或资源的完整路径。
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

        /// <summary>确认平台进程已停止，随后允许迁移。</summary>
        public void VerifyStoppedForMigration()
        {
            if (FindRunningProcess(Settings, true) != null || FindMediaHostProcess(Settings, true) != null)
                throw new InvalidOperationException("平台仍在运行，无法迁移数据。");
        }

        /// <summary>执行重启Restart处理。</summary>
        public PlatformOperationResult Restart()
        {
            // stopResult：保存操作结果。
            var stopResult = Stop();
            if (!stopResult.Success)
            {
                // stopResult：保存操作结果。
                return stopResult;
            }

            // 等待监听端口释放，避免刚停止就启动时出现端口占用。
            Thread.Sleep(800);
            return Start();
        }

        /// <summary>打开Browser。</summary>
        public void OpenBrowser()
        {
            // settings：当前加载或待保存的设置。
            var settings = Settings;
            try
            {
                Process.Start(new ProcessStartInfo(settings.BrowserUrl) { UseShellExecute = true });
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("打开管理界面失败。", ex);
            }
        }

        /// <summary>打开Logs。</summary>
        public void OpenLogs()
        {
            // directory：本次使用的目录。
            var directory = Settings.LogDirectory;
            try
            {
                Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo("explorer.exe", Quote(directory)) { UseShellExecute = true });
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("打开日志目录失败。", ex);
            }
        }

        /// <summary>释放Dispose。</summary>
        public void Dispose()
        {
            DisposeLogWriters();
            DisposeMediaHostLogWriters();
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

                if (_mediaHostProcess != null)
                {
                    _mediaHostProcess.OutputDataReceived -= OnMediaHostOutputDataReceived;
                    _mediaHostProcess.ErrorDataReceived -= OnMediaHostErrorDataReceived;
                    _mediaHostProcess.Exited -= OnMediaHostProcessExited;
                    _mediaHostProcess.Dispose();
                    _mediaHostProcess = null;
                }
            }
        }

        /// <summary>验证For Start是否满足约束。</summary>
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
                // ex：当前捕获并用于诊断的异常对象。
                catch (Exception ex)
                {
                    return "无法创建数据目录：" + ex.Message;
                }
            }

            if (!File.Exists(settings.DatabasePath))
            {
                return "数据库不存在，请先运行安装脚本完成首次启动。数据库路径：" + settings.DatabasePath;
            }

            if (settings.UsesRemoteMediaHost)
            {
                if (!File.Exists(settings.MediaHostDllPath))
                {
                    return "未找到独立媒体服务文件，请重新运行安装脚本：" + settings.MediaHostDllPath;
                }

                if (!IsLoopbackCoreEndpoint(settings.MediaHostCoreEndpoint))
                {
                    return "独立媒体服务通过 HTTP 连接 API 时只能使用回环地址，请将监听主机改为 0.0.0.0 或 127.0.0.1。";
                }
            }

            return null;
        }

        private static bool IsLoopbackCoreEndpoint(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return true;
            }

            if (uri.Scheme != Uri.UriSchemeHttp)
            {
                return false;
            }

            return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address)
                    && System.Net.IPAddress.IsLoopback(address));
        }

        /// <summary>启动独立媒体服务并等待存活检查，返回错误信息；成功时返回 null。</summary>
        private string? EnsureMediaHostStarted(TraySettings settings)
        {
            var existing = FindMediaHostProcess(settings);
            if (existing != null && CheckMediaHostHealth(settings))
            {
                return null;
            }

            if (existing == null)
            {
                try
                {
                    Directory.CreateDirectory(settings.LogDirectory);
                    _mediaHostStdoutWriter = CreateLogWriter(
                        Path.Combine(settings.LogDirectory, TrayConstants.MediaHostOutLogFileName));
                    _mediaHostStderrWriter = CreateLogWriter(
                        Path.Combine(settings.LogDirectory, TrayConstants.MediaHostErrorLogFileName));
                    lock (_syncRoot)
                    {
                        _mediaHostRecentError.Clear();
                    }

                    var startInfo = new ProcessStartInfo
                    {
                        FileName = TrayConstants.DotnetCommand,
                        Arguments = Quote(settings.MediaHostDllPath),
                        WorkingDirectory = settings.MediaHostDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    startInfo.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Production";
                    startInfo.EnvironmentVariables["DOTNET_ENVIRONMENT"] = "Production";
                    startInfo.EnvironmentVariables["ConnectionStrings__Media"] = "Data Source=" + settings.MediaDatabasePath;
                    startInfo.EnvironmentVariables["MediaHost__CoreEndpoint"] = settings.MediaHostCoreEndpoint;
                    if (!string.IsNullOrWhiteSpace(settings.RecordingRoot))
                    {
                        startInfo.EnvironmentVariables["RecordingStorage__Root"] = settings.RecordingRoot;
                    }

                    var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                    process.OutputDataReceived += OnMediaHostOutputDataReceived;
                    process.ErrorDataReceived += OnMediaHostErrorDataReceived;
                    process.Exited += OnMediaHostProcessExited;
                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    lock (_syncRoot)
                    {
                        _mediaHostProcess = process;
                    }
                }
                catch (Exception ex)
                {
                    TrayLog.Error("启动 RoomControl 媒体服务失败。", ex);
                    DisposeMediaHostLogWriters();
                    return "启动独立媒体服务失败：" + ex.Message;
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                Process? tracked;
                lock (_syncRoot)
                {
                    tracked = _mediaHostProcess;
                }

                if (tracked != null && HasExitedSafely(tracked))
                {
                    var mediaErrorTail = GetMediaHostRecentError();
                    DisposeMediaHostLogWriters();
                    lock (_syncRoot)
                    {
                        _mediaHostProcess = null;
                    }

                    var mediaDetail = string.IsNullOrWhiteSpace(mediaErrorTail)
                        ? "请查看日志：" + settings.LogDirectory
                        : "错误信息：" + mediaErrorTail;
                    return "独立媒体服务进程已退出。" + mediaDetail;
                }

                if (CheckMediaHostHealth(settings))
                {
                    TrayLog.Info("RoomControl 媒体服务已启动。");
                    return null;
                }

                Thread.Sleep(300);
            }

            return "独立媒体服务启动超时。请查看日志：" + settings.LogDirectory;
        }

        /// <summary>API 启动失败时停止已拉起的独立媒体服务。</summary>
        private void StopMediaHostIfRunning(TraySettings settings)
        {
            var info = FindMediaHostProcess(settings);
            if (info != null)
            {
                TerminateProcessTree(info.ProcessId);
            }

            Process? tracked;
            lock (_syncRoot)
            {
                tracked = _mediaHostProcess;
            }
            if (tracked != null)
            {
                try
                {
                    if (!HasExitedSafely(tracked))
                    {
                        tracked.Kill();
                    }
                }
                catch (Exception)
                {
                    // 进程可能已退出。
                }
            }

            DisposeMediaHostLogWriters();
        }

        private static bool CheckMediaHostHealth(TraySettings settings)
        {
            try
            {
                using (var response = HealthClient.GetAsync(settings.MediaHostHealthUrl).GetAwaiter().GetResult())
                {
                    return response.IsSuccessStatusCode;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasExitedSafely(Process process)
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

        /// <summary>查找独立媒体服务进程。</summary>
        private static ProcessInfo? FindMediaHostProcess(TraySettings settings, bool throwOnFailure = false)
        {
            var mediaHostDllPath = settings.MediaHostDllPath;
            var mediaHostExePath = settings.MediaHostExecutablePath;
            foreach (var processName in new[] { TrayConstants.DotnetProcessName, TrayConstants.MediaHostExeFileName })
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

                                    if (commandLine!.IndexOf(mediaHostDllPath, StringComparison.OrdinalIgnoreCase) >= 0
                                        || commandLine.IndexOf(mediaHostExePath, StringComparison.OrdinalIgnoreCase) >= 0)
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
                    TrayLog.Warn("查询媒体服务进程失败（" + processName + "）：" + ex.Message);
                }
            }

            return null;
        }

        /// <summary>检查托盘平台和 MediaMTX 健康状态。</summary>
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

        /// <summary>检查Media Mtx。</summary>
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

        /// <summary>判断是否满足Is Port In Use条件。</summary>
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

        /// <summary>查找Running Process。</summary>
        private static ProcessInfo? FindRunningProcess(TraySettings settings, bool throwOnFailure = false)
        {
            // apiDllPath：api Dll Path文件或目录路径。
            var apiDllPath = settings.ApiDllPath;
            // apiExePath：api Exe Path文件或目录路径。
            var apiExePath = settings.ApiExecutablePath;
            // processName：当前循环迭代出的元素。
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
                            // item：当前循环迭代出的元素。
                            foreach (ManagementObject item in results)
                            {
                                if (item == null)
                                {
                                    continue;
                                }

                                using (item)
                                {
                                    // commandLine：保存command Line值。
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
                                        // processId：process Id唯一标识。
                                        var processId = Convert.ToInt32(item["ProcessId"]);
                                        return new ProcessInfo { ProcessId = processId, CommandLine = commandLine };
                                    }
                                }
                            }
                        }
                    }
                }
                // ex：当前捕获并用于诊断的异常对象。
                catch (Exception ex)
                {
                    if (throwOnFailure)
                        throw new InvalidOperationException("无法确认平台进程已停止。", ex);
                    TrayLog.Warn("查询进程失败（" + processName + "）：" + ex.Message);
                }
            }

            return null;
        }

        /// <summary>判断是否满足Is Process Alive条件。</summary>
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

        /// <summary>创建Log Writer。</summary>
        private static StreamWriter CreateLogWriter(string path)
        {
            // stream：新创建的 流式读取或写入的资源。
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            // writer：保存writer值。
            var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.AutoFlush = true;
            // writer：保存writer值。
            return writer;
        }

        /// <summary>处理On Output Data Received事件并执行相应副作用。</summary>
        private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            WriteProcessOutput(_stdoutWriter, e.Data);
        }

        /// <summary>处理On Error Data Received事件并执行相应副作用。</summary>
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

        /// <summary>将Process Output写入目标。</summary>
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

        /// <summary>获取Recent Error。</summary>
        private string GetRecentError()
        {
            lock (_syncRoot)
            {
                return _recentError.ToString().Trim();
            }
        }

        /// <summary>处理独立媒体服务输出事件。</summary>
        private void OnMediaHostOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            WriteProcessOutput(_mediaHostStdoutWriter, e.Data);
        }

        /// <summary>处理独立媒体服务错误输出事件。</summary>
        private void OnMediaHostErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            WriteProcessOutput(_mediaHostStderrWriter, e.Data);
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (_syncRoot)
                {
                    _mediaHostRecentError.AppendLine(e.Data);
                    if (_mediaHostRecentError.Length > 4000)
                    {
                        _mediaHostRecentError.Remove(0, _mediaHostRecentError.Length - 4000);
                    }
                }
            }
        }

        private string GetMediaHostRecentError()
        {
            lock (_syncRoot)
            {
                return _mediaHostRecentError.ToString().Trim();
            }
        }

        /// <summary>处理独立媒体服务退出事件。</summary>
        private void OnMediaHostProcessExited(object? sender, EventArgs e)
        {
            lock (_syncRoot)
            {
                if (sender == null || !ReferenceEquals(sender, _mediaHostProcess))
                {
                    return;
                }

                DisposeMediaHostLogWriters();
                _mediaHostProcess.Dispose();
                _mediaHostProcess = null;
            }
        }

        /// <summary>释放独立媒体服务日志写入器。</summary>
        private void DisposeMediaHostLogWriters()
        {
            try
            {
                if (_mediaHostStdoutWriter != null)
                {
                    _mediaHostStdoutWriter.Dispose();
                    _mediaHostStdoutWriter = null;
                }
            }
            catch (Exception)
            {
                // 忽略日志关闭异常。
            }

            try
            {
                if (_mediaHostStderrWriter != null)
                {
                    _mediaHostStderrWriter.Dispose();
                    _mediaHostStderrWriter = null;
                }
            }
            catch (Exception)
            {
                // 忽略日志关闭异常。
            }
        }

        /// <summary>处理On Process Exited事件并执行相应副作用。</summary>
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

        /// <summary>释放Log Writers。</summary>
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

        /// <summary>为命令行参数加引号并处理空格或特殊字符。</summary>
        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        /// <summary>表示Process Info相关的数据和职责。</summary>
        private sealed class ProcessInfo
        {
            /// <summary>获取或设置ProcessId的当前值。</summary>
            public int ProcessId { get; set; }
            /// <summary>获取或设置CommandLine的当前值。</summary>
            public string CommandLine { get; set; } = string.Empty;
        }
    }
}
