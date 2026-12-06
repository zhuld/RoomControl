using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace RoomControl.Tray
{
    internal sealed class TraySettingsStore
    {
        public TraySettingsStore(string? configPath)
        {
            ConfigPath = string.IsNullOrWhiteSpace(configPath)
                ? ChooseDefaultPath()
                : Path.GetFullPath(configPath);
        }

        public string ConfigPath { get; private set; }

        public TraySettings Load()
        {
            if (File.Exists(ConfigPath))
            {
                try
                {
                    using (var stream = File.OpenRead(ConfigPath))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(TraySettings));
                        var settings = serializer.ReadObject(stream) as TraySettings;
                        if (settings != null)
                        {
                            settings.Normalize();
                            return settings;
                        }
                    }
                }
                catch (Exception ex)
                {
                    TrayLog.Error("读取托盘配置失败：" + ConfigPath, ex);
                }
            }

            var inferred = InferFromInstallScript();
            inferred.Normalize();
            return inferred;
        }

        public bool Save(TraySettings settings)
        {
            settings.Normalize();
            try
            {
                Write(ConfigPath, settings);
                return true;
            }
            catch (UnauthorizedAccessException ex)
            {
                TrayLog.Error("写入托盘配置失败：" + ConfigPath, ex);
                var fallback = TrayConstants.LocalConfigPath;
                if (!string.Equals(fallback, ConfigPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        ConfigPath = fallback;
                        Write(ConfigPath, settings);
                        return true;
                    }
                    catch (Exception fallbackError)
                    {
                        TrayLog.Error("写入备用托盘配置失败：" + fallback, fallbackError);
                    }
                }
            }
            catch (Exception ex)
            {
                TrayLog.Error("写入托盘配置失败：" + ConfigPath, ex);
            }

            return false;
        }

        private static void Write(string path, TraySettings settings)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var serializer = new DataContractJsonSerializer(typeof(TraySettings));
            using (var memory = new MemoryStream())
            {
                serializer.WriteObject(memory, settings);
                var content = Encoding.UTF8.GetString(memory.ToArray());
                var tempPath = path + ".tmp";
                File.WriteAllText(tempPath, content, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
        }

        private static string ChooseDefaultPath()
        {
            var localExists = File.Exists(TrayConstants.LocalConfigPath);
            var machineExists = File.Exists(TrayConstants.MachineConfigPath);
            if (localExists && !machineExists)
            {
                return TrayConstants.LocalConfigPath;
            }

            if (!localExists)
            {
                return TrayConstants.MachineConfigPath;
            }

            // 普通用户通常无法写公共配置，保存设置会回退到用户目录；取较新的文件，
            // 这样用户修改优先，而升级安装重写公共配置后也能同步新的安装参数。
            var localTime = File.GetLastWriteTimeUtc(TrayConstants.LocalConfigPath);
            var machineTime = File.GetLastWriteTimeUtc(TrayConstants.MachineConfigPath);
            return localTime >= machineTime ? TrayConstants.LocalConfigPath : TrayConstants.MachineConfigPath;
        }

        private static TraySettings InferFromInstallScript()
        {
            var settings = TraySettings.CreateDefault();
            var startScript = Path.Combine(TrayConstants.ExeDirectory, TrayConstants.StartScriptFileName);
            if (!File.Exists(startScript))
            {
                return settings;
            }

            try
            {
                var content = File.ReadAllText(startScript);
                settings.InstallDir = TrayConstants.ExeDirectory;

                var databaseMatch = Regex.Match(
                    content,
                    @"ConnectionStrings__RoomControl\s*=\s*'Data Source=(?<path>[^']+?)\\"
                        + Regex.Escape(TrayConstants.DatabaseFileName) + "'",
                    RegexOptions.IgnoreCase);
                if (databaseMatch.Success)
                {
                    var dataDir = databaseMatch.Groups["path"].Value.Replace("''", "'");
                    if (!string.IsNullOrWhiteSpace(dataDir))
                    {
                        settings.DataDir = dataDir;
                    }
                }

                var urlMatch = Regex.Match(
                    content,
                    @"ASPNETCORE_URLS\s*=\s*'(?<url>https?://[^']+)'",
                    RegexOptions.IgnoreCase);
                if (urlMatch.Success)
                {
                    string listenHost;
                    int listenPort;
                    if (TryParseListenUrl(urlMatch.Groups["url"].Value, out listenHost, out listenPort))
                    {
                        settings.ListenHost = listenHost;
                        settings.Port = listenPort;
                    }
                }

                var userMatch = Regex.Match(
                    content,
                    @"Authentication__AdminUser\s*=\s*'(?<user>(?:[^']|'')*)'",
                    RegexOptions.IgnoreCase);
                if (userMatch.Success)
                {
                    var user = userMatch.Groups["user"].Value.Replace("''", "'");
                    if (!string.IsNullOrWhiteSpace(user))
                    {
                        settings.AdminUser = user;
                    }
                }
            }
            catch (Exception ex)
            {
                TrayLog.Error("解析启动脚本失败：" + startScript, ex);
            }

            return settings;
        }

        private static bool TryParseListenUrl(string value, out string host, out int port)
        {
            host = TrayConstants.DefaultListenHost;
            port = TrayConstants.DefaultPort;
            var match = Regex.Match(
                value,
                @"^(?<scheme>https?)://(?<host>\[[^\]]+\]|[^/:]+)(?::(?<port>\d+))?",
                RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return false;
            }

            host = match.Groups["host"].Value;
            var portGroup = match.Groups["port"];
            if (portGroup.Success && int.TryParse(portGroup.Value, out var parsed))
            {
                port = parsed;
            }
            else
            {
                port = string.Equals(match.Groups["scheme"].Value, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
            }

            return true;
        }
    }
}
