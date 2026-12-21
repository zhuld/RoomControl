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
                ? TrayConstants.DefaultConfigPath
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
                try
                {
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
                catch (UnauthorizedAccessException) when (File.Exists(path))
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch (IOException ex) { TrayLog.Error("无法删除托盘配置临时文件：" + tempPath, ex); }
                        catch (UnauthorizedAccessException ex) { TrayLog.Error("无法删除托盘配置临时文件：" + tempPath, ex); }
                    }
                    TrayLog.Warn("无法替换托盘配置文件，改为直接更新：" + path);
                    WriteExistingFile(path, new UTF8Encoding(false).GetBytes(content));
                }
            }
        }

        private static void WriteExistingFile(string path, byte[] content)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                using var backup = new MemoryStream();
                stream.CopyTo(backup);
                try
                {
                    stream.Position = 0;
                    stream.Write(content, 0, content.Length);
                    stream.SetLength(content.Length);
                    stream.Flush(true);
                }
                catch (Exception writeError) when (writeError is IOException || writeError is UnauthorizedAccessException)
                {
                    try
                    {
                        stream.Position = 0;
                        backup.Position = 0;
                        backup.CopyTo(stream);
                        stream.SetLength(backup.Length);
                        stream.Flush(true);
                    }
                    catch (Exception restoreError) when (restoreError is IOException || restoreError is UnauthorizedAccessException)
                    {
                        throw new AggregateException("写入托盘配置失败，且无法恢复原配置。", writeError, restoreError);
                    }
                    throw;
                }
            }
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
