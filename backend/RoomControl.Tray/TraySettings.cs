using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text.Json;

namespace RoomControl.Tray
{
    /// <summary>保存Tray Settings相关的配置值。</summary>
    [DataContract]
    public sealed class TraySettings
    {
        /// <summary>获取或设置InstallDir的当前值。</summary>
        [DataMember(Name = "installDir", Order = 0)]
        public string InstallDir { get; set; } = string.Empty;

        /// <summary>获取或设置DataDir的当前值。</summary>
        [DataMember(Name = "dataDir", Order = 1)]
        public string DataDir { get; set; } = string.Empty;

        /// <summary>获取或设置Port的当前值。</summary>
        [DataMember(Name = "port", Order = 2)]
        public int Port { get; set; } = TrayConstants.DefaultPort;

        /// <summary>获取或设置ListenHost的当前值。</summary>
        [DataMember(Name = "listenHost", Order = 3)]
        public string ListenHost { get; set; } = TrayConstants.DefaultListenHost;

        /// <summary>获取或设置AutoStartWithWindows的当前值。</summary>
        [DataMember(Name = "autoStartWithWindows", Order = 4)]
        public bool AutoStartWithWindows { get; set; }

        /// <summary>获取或设置StartPlatformOnTrayLaunch的当前值。</summary>
        [DataMember(Name = "startPlatformOnTrayLaunch", Order = 5)]
        public bool StartPlatformOnTrayLaunch { get; set; } = true;

        /// <summary>获取或设置RecordingRoot的当前值。</summary>
        [DataMember(Name = "recordingRoot", Order = 6)]
        public string? RecordingRoot { get; set; }

        public string ApiDllPath
        {
            get { return Path.Combine(InstallDir, TrayConstants.ApiDllFileName); }
        }

        public string ApiExecutablePath
        {
            get { return Path.Combine(InstallDir, TrayConstants.ApiExeFileName); }
        }

        public string DatabasePath
        {
            get { return Path.Combine(DataDir, TrayConstants.DatabaseFileName); }
        }

        public string MediaDatabasePath
        {
            get { return Path.Combine(DataDir, TrayConstants.MediaDatabaseFileName); }
        }

        public string MediaHostDirectory
        {
            get { return Path.Combine(InstallDir, TrayConstants.MediaHostDirectoryName); }
        }

        public string MediaHostDllPath
        {
            get { return Path.Combine(MediaHostDirectory, TrayConstants.MediaHostDllFileName); }
        }

        public string MediaHostExecutablePath
        {
            get { return Path.Combine(MediaHostDirectory, TrayConstants.MediaHostExeFileName); }
        }

        /// <summary>API 配置未显式切换为 InProcess 时，媒体读写由独立媒体服务进程承担。</summary>
        public bool UsesRemoteMediaHost
        {
            get
            {
                var mode = ReadConfigurationValue(InstallDir, "MediaHost", "Mode", "MediaHost__Mode");
                return !string.Equals(mode?.Trim(), "InProcess", StringComparison.OrdinalIgnoreCase);
            }
        }

        public string GatewayDirectory
        {
            get { return Path.Combine(InstallDir, TrayConstants.GatewayDirectoryName); }
        }

        public string GatewayDllPath
        {
            get { return Path.Combine(GatewayDirectory, TrayConstants.GatewayDllFileName); }
        }

        public string GatewayExecutablePath
        {
            get { return Path.Combine(GatewayDirectory, TrayConstants.GatewayExeFileName); }
        }

        /// <summary>API 配置未显式切换为 InProcess 时，中控连接由独立 CIP 网关进程承担。</summary>
        public bool UsesRemoteControllerGateway
        {
            get
            {
                var mode = ReadConfigurationValue(InstallDir, "ControllerGateway", "Mode", "ControllerGateway__Mode");
                return !string.Equals(mode?.Trim(), "InProcess", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>独立 CIP 网关的监听地址，来自其生产配置或环境变量。</summary>
        public string GatewayListenUrl
        {
            get
            {
                var configured = ReadConfigurationValue(
                    GatewayDirectory, "Gateway", "ListenUrl", "Gateway__ListenUrl");
                return string.IsNullOrWhiteSpace(configured)
                    ? TrayConstants.DefaultGatewayListenUrl
                    : configured.Trim().TrimEnd('/');
            }
        }

        public string GatewayHealthUrl
        {
            get { return GatewayListenUrl + "/health/live"; }
        }

        /// <summary>独立媒体服务的监听地址，来自其生产配置或环境变量。</summary>
        public string MediaHostListenUrl
        {
            get
            {
                var configured = ReadConfigurationValue(
                    MediaHostDirectory, "MediaHost", "ListenUrl", "MediaHost__ListenUrl");
                return string.IsNullOrWhiteSpace(configured)
                    ? TrayConstants.DefaultMediaHostListenUrl
                    : configured.Trim().TrimEnd('/');
            }
        }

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
        public string EffectiveRecordingRoot()
        {
            if (!string.IsNullOrWhiteSpace(RecordingRoot)) return Path.GetFullPath(RecordingRoot);
            // configured：从配置中读取的值。
            var configured = ReadRecordingConfiguration("RecordingStorage")
                ?? string.Empty;
            if (string.IsNullOrWhiteSpace(configured)) configured = ReadRecordingConfiguration("Camera") ?? string.Empty;
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(DataDir, "recordings")
                : Path.GetFullPath(configured.Trim(), InstallDir);
        }

        /// <summary>返回旧版录像目录，用于迁移兼容；优先读取 Camera 配置，否则使用安装目录下的 data/recordings。</summary>
        public string LegacyRecordingRoot()
        {
            // configured：从配置中读取的值。
            var configured = ReadRecordingConfiguration("Camera");
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(InstallDir, "data", "recordings")
                : Path.GetFullPath(configured, InstallDir);
        }

        /// <summary>读取Recording Configuration并返回结果。</summary>
        private string? ReadRecordingConfiguration(string section)
        {
            var name = section == "Camera" ? "RecordingRoot" : "Root";
            return ReadConfigurationValue(InstallDir, section, name, section + "__" + name);
        }

        /// <summary>按 appsettings 文件顺序读取配置项，环境变量优先。</summary>
        private static string? ReadConfigurationValue(
            string directory, string section, string name, string environmentVariable)
        {
            var environment = Environment.GetEnvironmentVariable(environmentVariable);
            if (environment != null)
            {
                return environment;
            }

            string? value = null;
            foreach (var fileName in new[] { "appsettings.json", "appsettings.Production.json" })
            {
                var path = Path.Combine(directory, fileName);
                if (!File.Exists(path)) continue;
                try
                {
                    using var stream = File.OpenRead(path);
                    using var json = JsonDocument.Parse(stream, new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    if (TryGetProperty(json.RootElement, section, out var group) &&
                        TryGetProperty(group, name, out var entry))
                    {
                        value = entry.ValueKind == JsonValueKind.Null ? null : entry.GetString();
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    // 配置文件不可读或无法解析时忽略该文件，避免托盘界面因配置错误崩溃。
                }
            }
            return value;
        }

        /// <summary>尝试Get Property；失败时返回失败状态而不抛出预期外异常。</summary>
        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
                // property：当前循环迭代出的元素。
                foreach (var property in element.EnumerateObject())
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
            value = default;
            return false;
        }

        public string ListenUrl
        {
            get { return string.Format("http://{0}:{1}", ListenHost, Port); }
        }

        public string LocalHealthUrl
        {
            get { return string.Format("http://{0}:{1}", GetLocalHost(ListenHost), Port); }
        }

        public string BrowserUrl
        {
            get { return LocalHealthUrl; }
        }

        public string LogDirectory
        {
            get { return Path.Combine(DataDir, "logs"); }
        }

        public bool IsConfigured
        {
            get
            {
                return !string.IsNullOrWhiteSpace(InstallDir)
                    && !string.IsNullOrWhiteSpace(DataDir)
                    && File.Exists(ApiDllPath);
            }
        }

        /// <summary>执行Clone的具体处理。</summary>
        public TraySettings Clone()
        {
            return (TraySettings)MemberwiseClone();
        }

        /// <summary>规范化Normalize并更新对象状态。</summary>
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

        /// <summary>创建Default。</summary>
        public static TraySettings CreateDefault()
        {
            return new TraySettings
            {
                InstallDir = TrayConstants.ExeDirectory,
                DataDir = TrayConstants.DefaultDataDirectory
            };
        }

        /// <summary>规范化Directory并更新对象状态。</summary>
        private static string NormalizeDirectory(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            try
            {
                // fullPath：规范化后的完整路径。
                var fullPath = Path.GetFullPath(value.Trim());
                // root：目录或查找范围的根路径。
                var root = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrEmpty(root) && fullPath.Length <= root.Length)
                {
                    // root：目录或查找范围的根路径。
                    return root;
                }

                return fullPath.TrimEnd('\\');
            }
            catch (Exception)
            {
                return value.Trim().TrimEnd('\\');
            }
        }

        /// <summary>获取Local Host。</summary>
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

            // host：目标主机名或 IP 地址。
            return host;
        }
    }
}
