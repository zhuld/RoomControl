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
            // value：经判断或转换后的单个值。
            string? value = null;
            // name：当前循环迭代出的元素。
            foreach (var name in new[] { "appsettings.json", "appsettings.Production.json" })
            {
                // path：文件或资源的完整路径。
                var path = Path.Combine(InstallDir, name);
                if (!File.Exists(path)) continue;
                // stream：流式读取或写入的资源。
                using var stream = File.OpenRead(path);
                // json：解析出的 JSON 文档或片段。
                using var json = JsonDocument.Parse(stream, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (TryGetProperty(json.RootElement, section, out var group)
                    && TryGetProperty(group, section == "Camera" ? "RecordingRoot" : "Root", out var entry))
                    value = entry.ValueKind == JsonValueKind.Null ? null : entry.GetString();
            }
            return Environment.GetEnvironmentVariable(section + "__" + (section == "Camera" ? "RecordingRoot" : "Root")) ?? value;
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
