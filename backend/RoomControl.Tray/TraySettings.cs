using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text.Json;

namespace RoomControl.Tray
{
    /// <summary>托盘配置，序列化为程序目录下的 <c>RoomControl.Tray.json</c>。</summary>
    /// <remarks>所有目录属性均为绝对路径；修改数据目录或录像目录会触发存储迁移。</remarks>
    [DataContract]
    public sealed class TraySettings
    {
        /// <summary>平台安装目录，必须包含 <c>RoomControl.Api.dll</c>。</summary>
        [DataMember(Name = "installDir", Order = 0)]
        public string InstallDir { get; set; } = string.Empty;

        /// <summary>数据目录，保存核心/媒体数据库、密钥环、备份、日志和 MediaMTX 配置。</summary>
        [DataMember(Name = "dataDir", Order = 1)]
        public string DataDir { get; set; } = string.Empty;

        /// <summary>API 监听端口（1–65535），保存后需重启平台生效。</summary>
        [DataMember(Name = "port", Order = 2)]
        public int Port { get; set; } = TrayConstants.DefaultPort;

        /// <summary>API 监听地址；<c>0.0.0.0</c> 允许局域网访问，<c>127.0.0.1</c> 仅本机访问。</summary>
        [DataMember(Name = "listenHost", Order = 3)]
        public string ListenHost { get; set; } = TrayConstants.DefaultListenHost;

        /// <summary>是否在用户登录时将托盘加入当前用户自启动项。</summary>
        [DataMember(Name = "autoStartWithWindows", Order = 4)]
        public bool AutoStartWithWindows { get; set; }

        /// <summary>托盘启动时若平台未运行是否自动启动平台（服务部署时安装器强制写为 false）。</summary>
        [DataMember(Name = "startPlatformOnTrayLaunch", Order = 5)]
        public bool StartPlatformOnTrayLaunch { get; set; } = true;

        /// <summary>录像根目录；为空时由部署配置或 <c>&lt;数据目录&gt;\recordings</c> 决定，不能包含 <c>%</c>。</summary>
        [DataMember(Name = "recordingRoot", Order = 6)]
        public string? RecordingRoot { get; set; }

        /// <summary>安装目录下 API 的 dll 路径。</summary>
        public string ApiDllPath
        {
            get { return Path.Combine(InstallDir, TrayConstants.ApiDllFileName); }
        }

        /// <summary>安装目录下 API 的可执行文件路径。</summary>
        public string ApiExecutablePath
        {
            get { return Path.Combine(InstallDir, TrayConstants.ApiExeFileName); }
        }

        /// <summary>数据目录下核心 SQLite 数据库路径。</summary>
        public string DatabasePath
        {
            get { return Path.Combine(DataDir, TrayConstants.DatabaseFileName); }
        }

        /// <summary>数据目录下媒体 SQLite 数据库路径。</summary>
        public string MediaDatabasePath
        {
            get { return Path.Combine(DataDir, TrayConstants.MediaDatabaseFileName); }
        }

        /// <summary>安装目录下独立媒体服务所在子目录。</summary>
        public string MediaHostDirectory
        {
            get { return Path.Combine(InstallDir, TrayConstants.MediaHostDirectoryName); }
        }

        /// <summary>独立媒体服务入口程序集路径。</summary>
        public string MediaHostDllPath
        {
            get { return Path.Combine(MediaHostDirectory, TrayConstants.MediaHostDllFileName); }
        }

        /// <summary>独立媒体服务可执行文件路径。</summary>
        public string MediaHostExecutablePath
        {
            get { return Path.Combine(MediaHostDirectory, TrayConstants.MediaHostExeFileName); }
        }

        /// <summary>API 配置未显式切换为 <c>InProcess</c> 时，媒体读写由独立媒体服务进程承担。</summary>
        /// <remarks>同时读取环境变量 <c>MediaHost__Mode</c> 与安装目录下的 appsettings 文件，环境变量优先。</remarks>
        public bool UsesRemoteMediaHost
        {
            get
            {
                var mode = TrayDeploymentConfiguration.ReadValue(InstallDir, "MediaHost", "Mode", "MediaHost__Mode");
                return !string.Equals(mode?.Trim(), "InProcess", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>安装目录下独立 CIP 网关所在子目录。</summary>
        public string GatewayDirectory
        {
            get { return Path.Combine(InstallDir, TrayConstants.GatewayDirectoryName); }
        }

        /// <summary>独立 CIP 网关入口程序集路径。</summary>
        public string GatewayDllPath
        {
            get { return Path.Combine(GatewayDirectory, TrayConstants.GatewayDllFileName); }
        }

        /// <summary>独立 CIP 网关可执行文件路径。</summary>
        public string GatewayExecutablePath
        {
            get { return Path.Combine(GatewayDirectory, TrayConstants.GatewayExeFileName); }
        }

        /// <summary>API 配置未显式切换为 <c>InProcess</c> 时，中控连接由独立 CIP 网关进程承担。</summary>
        /// <remarks>读取环境变量 <c>ControllerGateway__Mode</c> 与安装目录下的 appsettings 文件。</remarks>
        public bool UsesRemoteControllerGateway
        {
            get
            {
                var mode = TrayDeploymentConfiguration.ReadValue(InstallDir, "ControllerGateway", "Mode", "ControllerGateway__Mode");
                return !string.Equals(mode?.Trim(), "InProcess", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>独立 CIP 网关的监听地址，来自其生产配置或环境变量。</summary>
        public string GatewayListenUrl
        {
            get
            {
                var configured = TrayDeploymentConfiguration.ReadValue(
                    GatewayDirectory, "Gateway", "ListenUrl", "Gateway__ListenUrl");
                return string.IsNullOrWhiteSpace(configured)
                    ? TrayConstants.DefaultGatewayListenUrl
                    : configured.Trim().TrimEnd('/');
            }
        }

        /// <summary>独立 CIP 网关的存活检查地址（<c>/health/live</c>）。</summary>
        public string GatewayHealthUrl
        {
            get { return GatewayListenUrl + "/health/live"; }
        }

        public string RealtimeHostDirectory => Path.Combine(InstallDir, "realtimehost");
        public string RealtimeHostDllPath => Path.Combine(RealtimeHostDirectory, "RoomControl.Realtime.Host.dll");
        public string SchedulerHostDirectory => Path.Combine(InstallDir, "schedulerhost");
        public string SchedulerHostDllPath => Path.Combine(SchedulerHostDirectory, "RoomControl.Scheduler.Host.dll");

        public bool UsesRemoteRealtimeHost => IsRemoteHost("RealtimeHost");
        public bool UsesRemoteSchedulerHost => IsRemoteHost("SchedulerHost");

        public string RealtimeHostHealthUrl =>
            GetHostHealthUrl(RealtimeHostDirectory, "RealtimeHost", "http://127.0.0.1:5093");
        public string SchedulerHostHealthUrl =>
            GetHostHealthUrl(SchedulerHostDirectory, "SchedulerHost", "http://127.0.0.1:5094");

        private bool IsRemoteHost(string section)
        {
            var mode = TrayDeploymentConfiguration.ReadValue(InstallDir, section, "Mode", section + "__Mode");
            return string.Equals(mode?.Trim(), "Remote", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetHostHealthUrl(string directory, string section, string defaultUrl)
        {
            var configured = TrayDeploymentConfiguration.ReadValue(directory, section, "ListenUrl", section + "__ListenUrl");
            return (string.IsNullOrWhiteSpace(configured) ? defaultUrl : configured.Trim().TrimEnd('/')) + "/health/live";
        }

        /// <summary>独立媒体服务的监听地址，来自其生产配置或环境变量。</summary>
        public string MediaHostListenUrl
        {
            get
            {
                var configured = TrayDeploymentConfiguration.ReadValue(
                    MediaHostDirectory, "MediaHost", "ListenUrl", "MediaHost__ListenUrl");
                return string.IsNullOrWhiteSpace(configured)
                    ? TrayConstants.DefaultMediaHostListenUrl
                    : configured.Trim().TrimEnd('/');
            }
        }

        /// <summary>独立媒体服务的存活检查地址（<c>/health/live</c>）。</summary>
        public string MediaHostHealthUrl
        {
            get { return MediaHostListenUrl + "/health/live"; }
        }

        /// <summary>独立媒体服务回访 API 的地址；HTTP 时必须是 loopback 地址。</summary>
        public string MediaHostCoreEndpoint
        {
            get { return "http://" + GetLocalHost(ListenHost) + ":" + Port; }
        }

        /// <summary>返回有效录像目录：优先使用显式配置，否则读取 RecordingStorage 或 Camera 配置，均无时使用数据目录下的 recordings。</summary>
        /// <remarks>相对路径按安装目录解析；用于启动环境变量、状态展示与存储迁移比较。</remarks>
        public string EffectiveRecordingRoot()
        {
            return TrayDeploymentConfiguration.ResolveEffectiveRecordingRoot(this);
        }

        /// <summary>返回旧版录像目录，用于迁移兼容；优先读取 Camera 配置，否则使用安装目录下的 data/recordings。</summary>
        /// <remarks>数据库迁移时 <c>StorageRoot</c> 为空的旧记录按该目录解析。</remarks>
        public string LegacyRecordingRoot()
        {
            return TrayDeploymentConfiguration.ResolveLegacyRecordingRoot(this);
        }

        /// <summary>API 传递给 <c>--urls</c> 的监听地址，按配置的监听主机与端口拼接。</summary>
        public string ListenUrl
        {
            get { return string.Format("http://{0}:{1}", ListenHost, Port); }
        }

        /// <summary>托盘从本机访问 API 使用的基地址；通配监听地址会转换为回环地址。</summary>
        public string LocalHealthUrl
        {
            get { return string.Format("http://{0}:{1}", GetLocalHost(ListenHost), Port); }
        }

        /// <summary>在默认浏览器中打开管理界面的地址，与 <see cref="LocalHealthUrl"/> 相同。</summary>
        public string BrowserUrl
        {
            get { return LocalHealthUrl; }
        }

        /// <summary>平台日志目录：<c>&lt;数据目录&gt;\logs</c>。</summary>
        public string LogDirectory
        {
            get { return Path.Combine(DataDir, "logs"); }
        }

        /// <summary>是否已具备启动条件：安装目录、数据目录非空且存在 <c>RoomControl.Api.dll</c>。</summary>
        public bool IsConfigured
        {
            get
            {
                return !string.IsNullOrWhiteSpace(InstallDir)
                    && !string.IsNullOrWhiteSpace(DataDir)
                    && File.Exists(ApiDllPath);
            }
        }

        /// <summary>创建浅拷贝，供设置窗口编辑或提交前保存快照，避免未确认的修改影响运行配置。</summary>
        public TraySettings Clone()
        {
            return (TraySettings)MemberwiseClone();
        }

        /// <summary>规范化目录、监听地址和端口：目录转为绝对路径并去掉末尾分隔符，非法端口退回默认端口。</summary>
        public void Normalize()
        {
            InstallDir = NormalizeDirectory(InstallDir);
            DataDir = NormalizeDirectory(DataDir);
            RecordingRoot = string.IsNullOrWhiteSpace(RecordingRoot)
                ? string.Empty
                : NormalizeDirectory(RecordingRoot);
            ListenHost = string.IsNullOrWhiteSpace(ListenHost)
                ? TrayConstants.DefaultListenHost
                : ListenHost.Trim();
            if (Port < 1 || Port > 65535)
            {
                Port = TrayConstants.DefaultPort;
            }
        }

        /// <summary>创建默认配置：安装目录为托盘程序所在目录，数据目录为 <c>%ProgramData%\RoomControl</c>。</summary>
        public static TraySettings CreateDefault()
        {
            return new TraySettings
            {
                InstallDir = TrayConstants.ExeDirectory,
                DataDir = TrayConstants.DefaultDataDirectory
            };
        }

        /// <summary>将目录转换为绝对路径并去除末尾反斜杠；根目录（如 <c>C:\</c>）保留其根形式，无法解析时退回去空格的原文。</summary>
        private static string NormalizeDirectory(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            try
            {
                var fullPath = Path.GetFullPath(value.Trim());
                var root = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrEmpty(root) && fullPath.Length <= root.Length)
                {
                    return root;
                }

                return fullPath.TrimEnd('\\');
            }
            catch (Exception)
            {
                return value.Trim().TrimEnd('\\');
            }
        }

        /// <summary>将通配监听地址映射为本机可访问的回环地址，用于健康检查和浏览器打开。</summary>
        private static string GetLocalHost(string host)
        {
            if (string.Equals(host, "::", StringComparison.Ordinal)
                || string.Equals(host, "[::]", StringComparison.Ordinal))
            {
                return "[::1]";
            }

            if (string.IsNullOrWhiteSpace(host)
                || string.Equals(host, "0.0.0.0", StringComparison.Ordinal)
                || string.Equals(host, "*", StringComparison.Ordinal)
                || string.Equals(host, "+", StringComparison.Ordinal))
            {
                return "127.0.0.1";
            }

            return host;
        }
    }
}
