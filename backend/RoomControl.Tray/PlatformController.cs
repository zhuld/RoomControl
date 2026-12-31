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
    /// <summary>托盘展示的平台运行状态。</summary>
    internal enum PlatformState
    {
        /// <summary>未配置有效安装目录或缺少 API 程序集。</summary>
        NotConfigured,
        /// <summary>未发现平台进程。</summary>
        Stopped,
        /// <summary>正在启动或重启，属于界面临时状态。</summary>
        Starting,
        /// <summary>API 及所启用的独立宿主均健康。</summary>
        Running,
        /// <summary>进程存在但 API 健康检查失败，或独立宿主未运行。</summary>
        Unhealthy,
        /// <summary>状态查询本身失败，无法确定。</summary>
        Error
    }

    /// <summary>平台状态快照，供托盘图标、提示文本与菜单展示。</summary>
    internal sealed class PlatformStatus
    {
        /// <summary>平台运行状态。</summary>
        public PlatformState State { get; set; }
        /// <summary>检测到的 API 进程 PID；未运行时为 0。</summary>
        public int ProcessId { get; set; }
        /// <summary>状态说明或错误详情。</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>MediaMTX 控制接口状态文本（运行中/不可用/状态未知）。</summary>
        public string MediaMtxStatus { get; set; } = "状态未知";

        /// <summary>是否应视为平台已启动：运行中和不健康（进程仍在）均返回 <c>true</c>。</summary>
        /// <remarks>不健康时菜单仍允许打开管理界面、停止或重启，但禁止重复启动。</remarks>
        public bool IsRunning
        {
            get { return State == PlatformState.Running || State == PlatformState.Unhealthy; }
        }
    }

    /// <summary>一次平台或模块控制操作的执行结果。</summary>
    internal sealed class PlatformOperationResult
    {
        /// <summary>操作是否成功。</summary>
        public bool Success { get; private set; }
        /// <summary>成功提示或失败原因，用于界面提示和命名管道响应。</summary>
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

    /// <summary>管理 RoomControl 平台进程（API、独立媒体服务、独立 CIP 网关）的启停、状态检测与健康检查。</summary>
    /// <remarks>
    /// 平台进程通过 WMI 按命令行中的安装路径匹配，避免误伤其他 dotnet 进程；健康状态通过 HTTP <c>/health</c> 与
    /// <c>/health/mediamtx</c> 判断。所有改变进程状态的操作由 <c>_operationSync</c> 串行化，跟踪的进程引用由 <c>_syncRoot</c> 保护。
    /// </remarks>
    internal sealed class PlatformController : IDisposable
    {
        /// <summary>共享 HTTP 客户端，用于健康检查；超时 2 秒，避免拖慢托盘刷新。</summary>
        private static readonly HttpClient HealthClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        /// <summary>保护进程引用、日志写入器与最近错误缓冲区等共享状态。</summary>
        private readonly object _syncRoot = new object();
        /// <summary>串行化托盘发起的平台与模块控制操作（可重入锁，供 Stop/Restart 内部嵌套调用）。</summary>
        private readonly object _operationSync = new object();
        /// <summary>API 标准错误尾部缓冲区，最多保留最近 4000 字符用于启动失败诊断。</summary>
        private readonly StringBuilder _recentError = new StringBuilder();
        /// <summary>独立媒体服务进程运行状态。</summary>
        private readonly CompanionHost _mediaHost = new CompanionHost(
            "独立媒体服务", TrayConstants.MediaHostOutLogFileName, TrayConstants.MediaHostErrorLogFileName);
        /// <summary>独立 CIP 网关进程运行状态。</summary>
        private readonly CompanionHost _gatewayHost = new CompanionHost(
            "独立 CIP 网关", TrayConstants.GatewayOutLogFileName, TrayConstants.GatewayErrorLogFileName);
        /// <summary>当前生效的托盘配置副本。</summary>
        private TraySettings _settings;
        /// <summary>托盘启动并跟踪的 API 进程；外部启动时可能为空。</summary>
        private Process? _process;
        /// <summary>API 标准输出日志写入器（<c>api-out.log</c>），进程退出或重新启动时释放。</summary>
        private StreamWriter? _stdoutWriter;
        /// <summary>API 标准错误日志写入器（<c>api-error.log</c>）。</summary>
        private StreamWriter? _stderrWriter;

        /// <summary>使用初始配置创建控制器（保存配置副本，不启动任何进程）。</summary>
        public PlatformController(TraySettings settings)
        {
            _settings = settings.Clone();
        }

        /// <summary>返回当前配置的副本，避免调用方修改内部控制状态。</summary>
        public TraySettings Settings
        {
            get { return _settings.Clone(); }
        }

        /// <summary>替换当前配置副本；后续启动、停止和状态查询按新路径与端口执行。</summary>
        public void UpdateSettings(TraySettings settings)
        {
            lock (_syncRoot)
            {
                _settings = settings.Clone();
            }
        }

        /// <summary>综合进程、API 健康、独立宿主健康与 MediaMTX 状态生成本次状态快照。</summary>
        /// <remarks>进程不存在时不会发起健康请求；API 不健康时 MediaMTX 状态保持默认“状态未知”。</remarks>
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
                if (settings.UsesRemoteMediaHost && !CheckHostHealth(settings.MediaHostHealthUrl))
                {
                    return new PlatformStatus
                    {
                        State = PlatformState.Unhealthy,
                        ProcessId = processInfo.ProcessId,
                        Message = "API 运行中，但独立媒体服务未运行",
                        MediaMtxStatus = CheckMediaMtx(settings)
                    };
                }

                if (settings.UsesRemoteControllerGateway && !CheckHostHealth(settings.GatewayHealthUrl))
                {
                    return new PlatformStatus
                    {
                        State = PlatformState.Unhealthy,
                        ProcessId = processInfo.ProcessId,
                        Message = "API 运行中，但独立 CIP 网关未运行",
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

        /// <summary>启动完整平台：校验配置，依次启动独立媒体服务、CIP 网关（按配置启用）和 API 并等待健康检查。</summary>
        /// <returns>成功返回启动提示；配置无效、端口占用、已有不健康进程或宿主启动失败时返回失败原因。</returns>
        /// <remarks>
        /// 若检测到已存在的 API 进程（例如安装脚本刚拉起），最多等待 15 秒健康检查通过后直接复用并补启缺失宿主；
        /// API 启动失败时会回滚停止本次拉起的独立宿主。
        /// </remarks>
        public PlatformOperationResult Start()
        {
            lock (_operationSync)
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
                            var companionStartError = EnsureRemoteCompanionsStarted(settings);
                            if (companionStartError != null)
                            {
                                return PlatformOperationResult.Fail(companionStartError);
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

                // 先启动独立媒体服务与 CIP 网关并等待存活检查，避免 API 启动阶段访问媒体数据或初始化网关失败。
                var hostsError = EnsureRemoteCompanionsStarted(settings);
                if (hostsError != null)
                {
                    StopRemoteCompanionsIfRunning(settings);
                    return PlatformOperationResult.Fail(hostsError);
                }

                return StartApiProcess(settings, stopCompanionsOnFailure: true, "平台已启动。");
            }
        }

        /// <summary>仅启动 API 进程，不启动、不停止独立媒体服务与 CIP 网关；API 重启时可复用已有宿主。</summary>
        public PlatformOperationResult StartApi()
        {
            lock (_operationSync)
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
                    if (CheckHealth(settings))
                    {
                        return PlatformOperationResult.Ok("API 服务已在运行。");
                    }

                    return PlatformOperationResult.Fail("检测到 RoomControl 进程（PID " + existing.ProcessId + "），但健康检查未通过。请先停止后再启动，或查看日志。");
                }

                if (IsPortInUse(settings.Port))
                {
                    return PlatformOperationResult.Fail("端口 " + settings.Port + " 已被占用，请更换端口或停止占用该端口的程序。");
                }

                return StartApiProcess(settings, stopCompanionsOnFailure: false, "API 服务已启动。");
            }
        }

        /// <summary>仅停止 API 进程树（含其拉起的 MediaMTX），保留独立媒体服务与 CIP 网关。</summary>
        public PlatformOperationResult StopApi()
        {
            lock (_operationSync)
            {
                var settings = Settings;
                var processId = FindApiProcessId(settings);
                if (!processId.HasValue)
                {
                    return PlatformOperationResult.Ok("API 服务当前未运行。");
                }

                try
                {
                    var apiError = TerminateProcessTree(processId.Value);
                    if (apiError != null)
                    {
                        return PlatformOperationResult.Fail(apiError);
                    }

                    TrayLog.Info("RoomControl API 已停止，PID=" + processId.Value + "。");
                    return PlatformOperationResult.Ok("API 服务已停止。");
                }
                catch (Exception ex)
                {
                    TrayLog.Error("停止 RoomControl API 失败。", ex);
                    return PlatformOperationResult.Fail("停止失败：" + ex.Message);
                }
            }
        }

        /// <summary>仅重启 API 进程，保留独立媒体服务与 CIP 网关。</summary>
        public PlatformOperationResult RestartApi()
        {
            lock (_operationSync)
            {
                var stopResult = StopApi();
                if (!stopResult.Success)
                {
                    return stopResult;
                }

                // 等待监听端口释放，避免刚停止就启动时出现端口占用。
                Thread.Sleep(800);
                return StartApi();
            }
        }

        /// <summary>单独启动独立媒体服务；API 配置为 InProcess 或服务部署时返回失败。</summary>
        public PlatformOperationResult StartMediaHost()
        {
            lock (_operationSync)
            {
                var settings = Settings;
                var validation = ValidateForStart(settings);
                if (validation != null)
                {
                    return PlatformOperationResult.Fail(validation);
                }

                return StartCompanionHost(
                    settings,
                    _mediaHost,
                    settings.MediaHostDllPath,
                    settings.MediaHostDirectory,
                    settings.MediaHostHealthUrl,
                    BuildMediaHostEnvironment(settings),
                    "媒体服务");
            }
        }

        /// <summary>单独停止独立媒体服务进程树；进程内模式返回失败。</summary>
        public PlatformOperationResult StopMediaHost()
        {
            lock (_operationSync)
            {
                var settings = Settings;
                return StopCompanionHost(
                    settings, _mediaHost, settings.MediaHostDllPath, settings.MediaHostHealthUrl, "媒体服务");
            }
        }

        /// <summary>重启独立媒体服务：先停止，等待 800 毫秒释放监听端口后重新启动。</summary>
        public PlatformOperationResult RestartMediaHost()
        {
            lock (_operationSync)
            {
                var stopResult = StopMediaHost();
                if (!stopResult.Success)
                {
                    return stopResult;
                }

                Thread.Sleep(800);
                return StartMediaHost();
            }
        }

        /// <summary>单独启动独立 CIP 网关；API 配置为 InProcess 或服务部署时返回失败。</summary>
        public PlatformOperationResult StartControllerGateway()
        {
            lock (_operationSync)
            {
                var settings = Settings;
                var validation = ValidateForStart(settings);
                if (validation != null)
                {
                    return PlatformOperationResult.Fail(validation);
                }

                return StartCompanionHost(
                    settings,
                    _gatewayHost,
                    settings.GatewayDllPath,
                    settings.GatewayDirectory,
                    settings.GatewayHealthUrl,
                    new Dictionary<string, string>(),
                    "CIP 网关");
            }
        }

        /// <summary>单独停止独立 CIP 网关进程树；进程内模式返回失败。</summary>
        public PlatformOperationResult StopControllerGateway()
        {
            lock (_operationSync)
            {
                var settings = Settings;
                return StopCompanionHost(
                    settings, _gatewayHost, settings.GatewayDllPath, settings.GatewayHealthUrl, "CIP 网关");
            }
        }

        /// <summary>重启独立 CIP 网关：先停止，等待 800 毫秒释放监听端口后重新启动。</summary>
        public PlatformOperationResult RestartControllerGateway()
        {
            lock (_operationSync)
            {
                var stopResult = StopControllerGateway();
                if (!stopResult.Success)
                {
                    return stopResult;
                }

                Thread.Sleep(800);
                return StartControllerGateway();
            }
        }

        /// <summary>以 <c>dotnet RoomControl.Api.dll --urls &lt;监听地址&gt;</c> 启动 API，重定向输出到日志并轮询健康检查。</summary>
        /// <param name="settings">启动所用配置。</param>
        /// <param name="stopCompanionsOnFailure">API 启动失败时是否一并停止已拉起的独立媒体服务与网关（完整启动时为 true）。</param>
        /// <param name="successMessage">健康检查通过后的成功提示。</param>
        /// <returns>健康检查通过（最长等待 45 秒）返回成功；进程提前退出或超时返回失败并附带最近错误输出。</returns>
        private PlatformOperationResult StartApiProcess(
            TraySettings settings,
            bool stopCompanionsOnFailure,
            string successMessage)
        {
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

                // 通过环境变量覆盖生产配置中的数据库、密钥环、日志目录、监听地址和 MediaMTX 配置路径。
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
            catch (Exception ex)
            {
                TrayLog.Error("启动 RoomControl 失败。", ex);
                DisposeLogWriters();
                if (stopCompanionsOnFailure)
                    StopRemoteCompanionsIfRunning(settings);
                return PlatformOperationResult.Fail("启动失败：" + ex.Message);
            }

            lock (_syncRoot)
            {
                _process = process;
            }

            // 最多等待 45 秒完成数据库初始化与监听；每 500ms 同时检查进程是否提前退出与 /health 是否可用。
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

                    if (stopCompanionsOnFailure)
                        StopRemoteCompanionsIfRunning(settings);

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

                    return PlatformOperationResult.Fail("API 进程已退出（代码 " + exitCode + "）。" + detail);
                }

                if (CheckHealth(settings))
                {
                    TrayLog.Info("RoomControl 已启动，PID=" + process.Id + "。");
                    return PlatformOperationResult.Ok(successMessage);
                }

                Thread.Sleep(500);
            }

            return PlatformOperationResult.Fail("API 启动超时。请查看日志：" + settings.LogDirectory);
        }

        /// <summary>查找当前运行的 API 进程 PID：优先按命令行匹配，其次回退到托盘跟踪的进程句柄。</summary>
        private int? FindApiProcessId(TraySettings settings)
        {
            var processInfo = FindRunningProcess(settings);
            if (processInfo != null)
            {
                return processInfo.ProcessId;
            }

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
                        return tracked.Id;
                    }
                }
                catch (InvalidOperationException)
                {
                    // 进程已退出。
                }
            }

            return null;
        }

        /// <summary>启动独立宿主进程（媒体服务或 CIP 网关）并等待存活检查；检测到同一路径进程已健康运行时直接返回成功。</summary>
        /// <param name="settings">当前配置。</param>
        /// <param name="host">宿主状态记录。</param>
        /// <param name="dllPath">宿主入口 dll 路径，用于匹配已有进程。</param>
        /// <param name="workingDirectory">宿主工作目录（包含其 appsettings.Production.json）。</param>
        /// <param name="healthUrl">宿主 <c>/health/live</c> 地址。</param>
        /// <param name="environment">附加环境变量。</param>
        /// <param name="displayName">日志和提示中使用的宿主名称。</param>
        private PlatformOperationResult StartCompanionHost(
            TraySettings settings,
            CompanionHost host,
            string dllPath,
            string workingDirectory,
            string healthUrl,
            IReadOnlyDictionary<string, string> environment,
            string displayName)
        {
            var remote = ReferenceEquals(host, _mediaHost) ? settings.UsesRemoteMediaHost : settings.UsesRemoteControllerGateway;
            if (!remote)
            {
                return PlatformOperationResult.Fail(displayName + "当前为进程内模式，无法单独控制。");
            }

            var existing = FindCompanionHostProcess(dllPath, host.DisplayName);
            if (existing != null && CheckHostHealth(healthUrl))
            {
                return PlatformOperationResult.Ok(displayName + "已在运行。");
            }

            var error = EnsureCompanionHostStarted(settings, host, dllPath, workingDirectory, healthUrl, environment);
            return error == null
                ? PlatformOperationResult.Ok(displayName + "已启动。")
                : PlatformOperationResult.Fail(error);
        }

        /// <summary>停止独立宿主进程树并释放其日志写入器；未运行时仍按成功返回。</summary>
        private PlatformOperationResult StopCompanionHost(
            TraySettings settings,
            CompanionHost host,
            string dllPath,
            string healthUrl,
            string displayName)
        {
            var remote = ReferenceEquals(host, _mediaHost) ? settings.UsesRemoteMediaHost : settings.UsesRemoteControllerGateway;
            if (!remote)
            {
                return PlatformOperationResult.Fail(displayName + "当前为进程内模式，无法单独控制。");
            }

            var info = FindCompanionHostProcess(dllPath, host.DisplayName);
            if (info == null)
            {
                // 命令行未匹配到进程时仍清理跟踪句柄与日志写入器，避免残留资源。
                StopCompanionHostIfRunning(settings, host, dllPath);
                return PlatformOperationResult.Ok(displayName + "当前未运行。");
            }

            var error = TerminateProcessTree(info.ProcessId);
            if (error != null)
            {
                return PlatformOperationResult.Fail(error);
            }

            StopCompanionHostIfRunning(settings, host, dllPath);
            TrayLog.Info("RoomControl " + displayName + "已停止，PID=" + info.ProcessId + "。");
            return PlatformOperationResult.Ok(displayName + "已停止。");
        }

        /// <summary>构造独立媒体服务启动所需的环境变量：媒体数据库连接、回访 API 地址及可选录像根目录。</summary>
        /// <remarks>共享密钥、监听地址和 MediaMTX 配置由 mediahost 目录下的生产配置文件提供。</remarks>
        private static Dictionary<string, string> BuildMediaHostEnvironment(TraySettings settings)
        {
            var mediaEnvironment = new Dictionary<string, string>
            {
                ["ConnectionStrings__Media"] = "Data Source=" + settings.MediaDatabasePath,
                ["MediaHost__CoreEndpoint"] = settings.MediaHostCoreEndpoint
            };
            if (!string.IsNullOrWhiteSpace(settings.RecordingRoot))
            {
                mediaEnvironment["RecordingStorage__Root"] = settings.RecordingRoot;
            }

            return mediaEnvironment;
        }

        /// <summary>停止完整平台：按 API、CIP 网关、独立媒体服务的顺序终止各自进程树。</summary>
        /// <remarks>通过 <c>_operationSync</c> 与启动/重启/模块操作互斥，内部调用 <see cref="StopCore"/>。</remarks>
        public PlatformOperationResult Stop()
        {
            lock (_operationSync)
            {
                return StopCore();
            }
        }

        private PlatformOperationResult StopCore()
        {
            var settings = Settings;
            var processInfo = FindRunningProcess(settings);
            int? processId = processInfo == null ? (int?)null : processInfo.ProcessId;
            if (!processId.HasValue)
            {
                // WMI 未找到时回退到托盘自己启动并跟踪的进程句柄。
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

            // mediaHostInfo/gatewayHostInfo：独立宿主进程；进程内模式或服务托管时为空。
            var mediaHostInfo = GetCompanionHostProcessInfo(
                _mediaHost, settings.MediaHostDllPath, settings.UsesRemoteMediaHost);
            var gatewayHostInfo = GetCompanionHostProcessInfo(
                _gatewayHost, settings.GatewayDllPath, settings.UsesRemoteControllerGateway);

            if (!processId.HasValue && mediaHostInfo == null && gatewayHostInfo == null)
            {
                return PlatformOperationResult.Ok("平台当前未运行。");
            }

            try
            {
                // 先停 API（其退出时会停止 MediaMTX），再停网关，最后停媒体服务。
                if (processId.HasValue)
                {
                    var apiError = TerminateProcessTree(processId.Value);
                    if (apiError != null)
                    {
                        return PlatformOperationResult.Fail(apiError);
                    }
                    TrayLog.Info("RoomControl 已停止，PID=" + processId.Value + "。");
                }

                if (gatewayHostInfo != null)
                {
                    var gatewayError = TerminateProcessTree(gatewayHostInfo.ProcessId);
                    if (gatewayError != null)
                    {
                        return PlatformOperationResult.Fail(gatewayError);
                    }
                    TrayLog.Info("RoomControl CIP 网关已停止，PID=" + gatewayHostInfo.ProcessId + "。");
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
            catch (Exception ex)
            {
                TrayLog.Error("停止 RoomControl 失败。", ex);
                return PlatformOperationResult.Fail("停止失败：" + ex.Message);
            }
        }

        /// <summary>终止目标进程及其子进程，返回错误信息；成功时返回 null。</summary>
        private static string? TerminateProcessTree(int processId)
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

        /// <summary>确认平台进程已停止，随后允许迁移。</summary>
        public void VerifyStoppedForMigration()
        {
            if (FindRunningProcess(Settings, true) != null)
                throw new InvalidOperationException("平台仍在运行，无法迁移数据。");
            var settings = Settings;
            if (FindCompanionHostProcess(settings.MediaHostDllPath, _mediaHost.DisplayName, true) != null ||
                FindCompanionHostProcess(settings.GatewayDllPath, _gatewayHost.DisplayName, true) != null)
            {
                throw new InvalidOperationException("平台仍在运行，无法迁移数据。");
            }
        }

        /// <summary>先停止平台并等待端口释放，再重新启动整个平台。</summary>
        public PlatformOperationResult Restart()
        {
            lock (_operationSync)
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
        }

        /// <summary>在默认浏览器中打开管理界面地址。</summary>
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

        /// <summary>在资源管理器中打开日志目录，目录不存在时先创建。</summary>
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

        /// <summary>释放托盘控制器持有的进程句柄与日志写入器，供应用退出时调用。</summary>
        public void Dispose()
        {
            DisposeLogWriters();
            DisposeCompanionHostWriters(_mediaHost);
            DisposeCompanionHostWriters(_gatewayHost);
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

                DisposeCompanionHostProcess(_mediaHost);
                DisposeCompanionHostProcess(_gatewayHost);
            }
        }

        private static void DisposeCompanionHostProcess(CompanionHost host)
        {
            if (host.Process != null)
            {
                host.Process.Dispose();
                host.Process = null;
            }
        }

        /// <summary>启动前校验安装目录、数据目录、数据库与独立宿主文件依赖；通过时返回 null。</summary>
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

            if (settings.UsesRemoteControllerGateway && !File.Exists(settings.GatewayDllPath))
            {
                return "未找到独立 CIP 网关文件，请重新运行安装脚本：" + settings.GatewayDllPath;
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

        /// <summary>按配置启动独立媒体服务与 CIP 网关并等待存活检查，返回错误信息；成功时返回 null。</summary>
        private string? EnsureRemoteCompanionsStarted(TraySettings settings)
        {
            if (settings.UsesRemoteMediaHost)
            {
                // 先启动独立媒体服务并等待存活检查，避免 API 启动阶段访问媒体数据失败。
                var mediaError = EnsureCompanionHostStarted(settings, _mediaHost, settings.MediaHostDllPath,
                    settings.MediaHostDirectory, settings.MediaHostHealthUrl, BuildMediaHostEnvironment(settings));
                if (mediaError != null)
                {
                    return mediaError;
                }
            }

            if (settings.UsesRemoteControllerGateway)
            {
                var gatewayError = EnsureCompanionHostStarted(settings, _gatewayHost, settings.GatewayDllPath,
                    settings.GatewayDirectory, settings.GatewayHealthUrl, new Dictionary<string, string>());
                if (gatewayError != null)
                {
                    StopCompanionHostIfRunning(settings, _mediaHost, settings.MediaHostDllPath);
                    return gatewayError;
                }
            }

            return null;
        }

        private void StopRemoteCompanionsIfRunning(TraySettings settings)
        {
            if (settings.UsesRemoteControllerGateway)
            {
                StopCompanionHostIfRunning(settings, _gatewayHost, settings.GatewayDllPath);
            }
            if (settings.UsesRemoteMediaHost)
            {
                StopCompanionHostIfRunning(settings, _mediaHost, settings.MediaHostDllPath);
            }
        }

        private string? EnsureCompanionHostStarted(
            TraySettings settings,
            CompanionHost host,
            string dllPath,
            string workingDirectory,
            string healthUrl,
            IReadOnlyDictionary<string, string> environment)
        {
            var existing = FindCompanionHostProcess(dllPath, host.DisplayName);
            if (existing != null && CheckHostHealth(healthUrl))
            {
                return null;
            }

            if (existing == null)
            {
                try
                {
                    Directory.CreateDirectory(settings.LogDirectory);
                    host.StdoutWriter = CreateLogWriter(Path.Combine(settings.LogDirectory, host.OutLogFileName));
                    host.StderrWriter = CreateLogWriter(Path.Combine(settings.LogDirectory, host.ErrorLogFileName));
                    lock (_syncRoot)
                    {
                        host.RecentError.Clear();
                    }

                    var startInfo = new ProcessStartInfo
                    {
                        FileName = TrayConstants.DotnetCommand,
                        Arguments = Quote(dllPath),
                        WorkingDirectory = workingDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    startInfo.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Production";
                    startInfo.EnvironmentVariables["DOTNET_ENVIRONMENT"] = "Production";
                    foreach (var pair in environment)
                    {
                        startInfo.EnvironmentVariables[pair.Key] = pair.Value;
                    }

                    var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                    process.OutputDataReceived += (sender, args) => WriteProcessOutput(host.StdoutWriter, args.Data);
                    process.ErrorDataReceived += (sender, args) =>
                    {
                        WriteProcessOutput(host.StderrWriter, args.Data);
                        if (!string.IsNullOrWhiteSpace(args.Data))
                        {
                            lock (_syncRoot)
                            {
                                host.RecentError.AppendLine(args.Data);
                                if (host.RecentError.Length > 4000)
                                {
                                    host.RecentError.Remove(0, host.RecentError.Length - 4000);
                                }
                            }
                        }
                    };
                    process.Exited += (sender, args) =>
                    {
                        lock (_syncRoot)
                        {
                            if (sender == null || !ReferenceEquals(sender, host.Process))
                            {
                                return;
                            }

                            DisposeCompanionHostWritersCore(host);
                            host.Process.Dispose();
                            host.Process = null;
                        }
                    };
                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    lock (_syncRoot)
                    {
                        host.Process = process;
                    }
                }
                catch (Exception ex)
                {
                    TrayLog.Error("启动 RoomControl " + host.DisplayName + "失败。", ex);
                    DisposeCompanionHostWriters(host);
                    return "启动" + host.DisplayName + "失败：" + ex.Message;
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                Process? tracked;
                lock (_syncRoot)
                {
                    tracked = host.Process;
                }

                if (tracked != null && HasExitedSafely(tracked))
                {
                    var errorTail = GetCompanionHostRecentError(host);
                    DisposeCompanionHostWriters(host);
                    lock (_syncRoot)
                    {
                        host.Process = null;
                    }

                    var detail = string.IsNullOrWhiteSpace(errorTail)
                        ? "请查看日志：" + settings.LogDirectory
                        : "错误信息：" + errorTail;
                    return host.DisplayName + "进程已退出。" + detail;
                }

                if (CheckHostHealth(healthUrl))
                {
                    TrayLog.Info("RoomControl " + host.DisplayName + "已启动。");
                    return null;
                }

                Thread.Sleep(300);
            }

            return host.DisplayName + "启动超时。请查看日志：" + settings.LogDirectory;
        }

        /// <summary>API 启动失败时停止已拉起的独立宿主进程。</summary>
        private void StopCompanionHostIfRunning(TraySettings settings, CompanionHost host, string dllPath)
        {
            var info = FindCompanionHostProcess(dllPath, host.DisplayName);
            if (info != null)
            {
                TerminateProcessTree(info.ProcessId);
            }

            Process? tracked;
            lock (_syncRoot)
            {
                tracked = host.Process;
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

            DisposeCompanionHostWriters(host);
        }

        private ProcessInfo? GetCompanionHostProcessInfo(CompanionHost host, string dllPath, bool remote)
        {
            if (!remote)
            {
                return null;
            }

            var found = FindCompanionHostProcess(dllPath, host.DisplayName);
            if (found != null)
            {
                return found;
            }

            lock (_syncRoot)
            {
                if (host.Process != null)
                {
                    try
                    {
                        if (!host.Process.HasExited)
                        {
                            return new ProcessInfo { ProcessId = host.Process.Id };
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // 进程已退出。
                    }
                }
            }
            return null;
        }

        private static bool CheckHostHealth(string healthUrl)
        {
            try
            {
                using (var response = HealthClient.GetAsync(healthUrl).GetAwaiter().GetResult())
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

        /// <summary>查找独立媒体服务或 CIP 网关进程。</summary>
        private static ProcessInfo? FindCompanionHostProcess(string dllPath, string displayName, bool throwOnFailure = false)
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

                                    if (CommandLineReferencesPath(commandLine!, dllPath)
                                        || CommandLineReferencesPath(commandLine, exePath))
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

        /// <summary>检查本机是否已有 TCP 监听占用指定端口；查询失败时保守返回 false。</summary>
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

        /// <summary>通过 WMI 按命令行匹配正在运行的 API 进程（dotnet 托管或直接可执行文件）。</summary>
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

                                    // 命令行参数中存在与当前配置完全一致的 API 路径才视为目标进程，避免误杀其他应用。
                                    if (CommandLineReferencesPath(commandLine!, apiDllPath)
                                        || CommandLineReferencesPath(commandLine, apiExePath))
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

        /// <summary>以追加、共享读写方式打开日志文件，使用无 BOM 的 UTF-8 并立即刷新。</summary>
        private static StreamWriter CreateLogWriter(string path)
        {
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.AutoFlush = true;
            return writer;
        }

        /// <summary>把 API 标准输出逐行转发到日志文件。</summary>
        private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            WriteProcessOutput(_stdoutWriter, e.Data);
        }

        /// <summary>把标准错误写入日志，并保留最近 4000 字符供状态提示展示。</summary>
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

        /// <summary>安全写入一行进程输出；写入器或行内容为空时跳过。</summary>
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

        /// <summary>读取最近捕获的 API 错误输出文本，用于托盘气泡提示。</summary>
        private string GetRecentError()
        {
            lock (_syncRoot)
            {
                return _recentError.ToString().Trim();
            }
        }

        private string GetCompanionHostRecentError(CompanionHost host)
        {
            lock (_syncRoot)
            {
                return host.RecentError.ToString().Trim();
            }
        }

        /// <summary>释放独立宿主进程日志写入器。</summary>
        private static void DisposeCompanionHostWriters(CompanionHost host)
        {
            DisposeCompanionHostWritersCore(host);
        }

        private static void DisposeCompanionHostWritersCore(CompanionHost host)
        {
            try
            {
                if (host.StdoutWriter != null)
                {
                    host.StdoutWriter.Dispose();
                    host.StdoutWriter = null;
                }
            }
            catch (Exception)
            {
                // 忽略日志关闭异常。
            }

            try
            {
                if (host.StderrWriter != null)
                {
                    host.StderrWriter.Dispose();
                    host.StderrWriter = null;
                }
            }
            catch (Exception)
            {
                // 忽略日志关闭异常。
            }
        }

        /// <summary>API 进程退出时释放其句柄与日志写入器；忽略已过期的旧进程事件。</summary>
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

        /// <summary>逐个释放标准输出与标准错误日志写入器，忽略关闭时的异常。</summary>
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

        /// <summary>按 Windows 命令行规则为单个参数加引号并转义反斜杠/双引号。</summary>
        private static string Quote(string value)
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
        private static bool CommandLineReferencesPath(string commandLine, string path)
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

        /// <summary>保存独立宿主进程（媒体服务/CIP 网关）的运行状态与日志。</summary>
        private sealed class CompanionHost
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

        /// <summary>WMI 查询到的 API 进程标识与完整命令行。</summary>
        private sealed class ProcessInfo
        {
            public int ProcessId { get; set; }
            public string CommandLine { get; set; } = string.Empty;
        }
    }
}
