using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text.Json;

namespace RoomControl.Tray
{
    [DataContract]
    public sealed class TraySettings
    {
        [DataMember(Name = "installDir", Order = 0)]
        public string InstallDir { get; set; } = string.Empty;

        [DataMember(Name = "dataDir", Order = 1)]
        public string DataDir { get; set; } = string.Empty;

        [DataMember(Name = "port", Order = 2)]
        public int Port { get; set; } = TrayConstants.DefaultPort;

        [DataMember(Name = "listenHost", Order = 3)]
        public string ListenHost { get; set; } = TrayConstants.DefaultListenHost;

        [DataMember(Name = "adminUser", Order = 4)]
        public string AdminUser { get; set; } = TrayConstants.DefaultAdminUser;

        [DataMember(Name = "autoStartWithWindows", Order = 5)]
        public bool AutoStartWithWindows { get; set; }

        [DataMember(Name = "startPlatformOnTrayLaunch", Order = 6)]
        public bool StartPlatformOnTrayLaunch { get; set; } = true;

        [DataMember(Name = "recordingRoot", Order = 7)]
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

        public string EffectiveRecordingRoot()
        {
            if (!string.IsNullOrWhiteSpace(RecordingRoot)) return Path.GetFullPath(RecordingRoot);
            var configured = ReadRecordingConfiguration("RecordingStorage")
                ?? string.Empty;
            if (string.IsNullOrWhiteSpace(configured)) configured = ReadRecordingConfiguration("Camera") ?? string.Empty;
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(DataDir, "recordings")
                : Path.GetFullPath(configured.Trim(), InstallDir);
        }

        public string LegacyRecordingRoot()
        {
            var configured = ReadRecordingConfiguration("Camera");
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(InstallDir, "data", "recordings")
                : Path.GetFullPath(configured, InstallDir);
        }

        private string? ReadRecordingConfiguration(string section)
        {
            string? value = null;
            foreach (var name in new[] { "appsettings.json", "appsettings.Production.json" })
            {
                var path = Path.Combine(InstallDir, name);
                if (!File.Exists(path)) continue;
                using var stream = File.OpenRead(path);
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

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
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

        public TraySettings Clone()
        {
            return (TraySettings)MemberwiseClone();
        }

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
            AdminUser = string.IsNullOrWhiteSpace(AdminUser) ? TrayConstants.DefaultAdminUser : AdminUser.Trim();
            if (Port < 1 || Port > 65535)
            {
                Port = TrayConstants.DefaultPort;
            }
        }

        public static TraySettings CreateDefault()
        {
            return new TraySettings
            {
                InstallDir = TrayConstants.ExeDirectory,
                DataDir = TrayConstants.DefaultDataDirectory
            };
        }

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
