using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace RoomControl.Tray
{
    /// <summary>保存并维护Tray Settings Store状态及其生命周期。</summary>
    internal sealed class TraySettingsStore
    {
        /// <summary>执行Tray Settings Store的具体处理。</summary>
        public TraySettingsStore(string? configPath)
        {
            ConfigPath = string.IsNullOrWhiteSpace(configPath)
                ? TrayConstants.DefaultConfigPath
                : Path.GetFullPath(configPath);
        }

        /// <summary>获取或设置ConfigPath的当前值。</summary>
        public string ConfigPath { get; private set; }

        /// <summary>加载Load。</summary>
        public TraySettings Load()
        {
            if (File.Exists(ConfigPath))
            {
                try
                {
                    using (var stream = File.OpenRead(ConfigPath))
                    {
                        // serializer：保存serializer值。
                        var serializer = new DataContractJsonSerializer(typeof(TraySettings));
                        // settings：当前加载或待保存的设置。
                        var settings = serializer.ReadObject(stream) as TraySettings;
                        if (settings != null)
                        {
                            settings.Normalize();
                            // settings：当前加载或待保存的设置。
                            return settings;
                        }
                    }
                }
                // ex：当前捕获并用于诊断的异常对象。
                catch (Exception ex)
                {
                    TrayLog.Error("读取托盘配置失败：" + ConfigPath, ex);
                }
            }

            // inferred：保存inferred值。
            var inferred = InferFromInstallScript();
            inferred.Normalize();
            // inferred：保存inferred值。
            return inferred;
        }

        /// <summary>保存Save。</summary>
        public bool Save(TraySettings settings)
        {
            settings.Normalize();
            try
            {
                Write(ConfigPath, settings);
                return true;
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("写入托盘配置失败：" + ConfigPath, ex);
            }

            return false;
        }

        /// <summary>将Write写入目标。</summary>
        private static void Write(string path, TraySettings settings)
        {
            // directory：本次使用的目录。
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // serializer：保存serializer值。
            var serializer = new DataContractJsonSerializer(typeof(TraySettings));
            using (var memory = new MemoryStream())
            {
                serializer.WriteObject(memory, settings);
                // content：保存content值。
                var content = Encoding.UTF8.GetString(memory.ToArray());
                // tempPath：temp Path文件或目录路径。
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
                        // ex：当前捕获并用于诊断的异常对象。
                        catch (IOException ex) { TrayLog.Error("无法删除托盘配置临时文件：" + tempPath, ex); }
                        // ex：当前捕获并用于诊断的异常对象。
                        catch (UnauthorizedAccessException ex) { TrayLog.Error("无法删除托盘配置临时文件：" + tempPath, ex); }
                    }
                    TrayLog.Warn("无法替换托盘配置文件，改为直接更新：" + path);
                    WriteExistingFile(path, new UTF8Encoding(false).GetBytes(content));
                }
            }
        }

        /// <summary>将Existing File写入目标。</summary>
        private static void WriteExistingFile(string path, byte[] content)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // backup：新创建的 迁移或轮转前创建的备份。
                using var backup = new MemoryStream();
                stream.CopyTo(backup);
                try
                {
                    stream.Position = 0;
                    stream.Write(content, 0, content.Length);
                    stream.SetLength(content.Length);
                    stream.Flush(true);
                }
                // writeError：当前捕获并用于诊断的异常对象。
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
                    // restoreError：当前捕获并用于诊断的异常对象。
                    catch (Exception restoreError) when (restoreError is IOException || restoreError is UnauthorizedAccessException)
                    {
                        throw new AggregateException("写入托盘配置失败，且无法恢复原配置。", writeError, restoreError);
                    }
                    throw;
                }
            }
        }

        /// <summary>执行Infer From Install Script的具体处理。</summary>
        private static TraySettings InferFromInstallScript()
        {
            // settings：当前加载或待保存的设置。
            var settings = TraySettings.CreateDefault();
            // startScript：保存start Script值。
            var startScript = Path.Combine(TrayConstants.ExeDirectory, TrayConstants.StartScriptFileName);
            if (!File.Exists(startScript))
            {
                // settings：当前加载或待保存的设置。
                return settings;
            }

            try
            {
                // content：保存content值。
                var content = File.ReadAllText(startScript);
                settings.InstallDir = TrayConstants.ExeDirectory;

                // databaseMatch：保存database Match值。
                var databaseMatch = Regex.Match(
                    content,
                    @"ConnectionStrings__RoomControl\s*=\s*'Data Source=(?<path>[^']+?)\\"
                        + Regex.Escape(TrayConstants.DatabaseFileName) + "'",
                    RegexOptions.IgnoreCase);
                if (databaseMatch.Success)
                {
                    // dataDir：保存data Dir值。
                    var dataDir = databaseMatch.Groups["path"].Value.Replace("''", "'");
                    if (!string.IsNullOrWhiteSpace(dataDir))
                    {
                        settings.DataDir = dataDir;
                    }
                }

                // urlMatch：保存url Match值。
                var urlMatch = Regex.Match(
                    content,
                    @"ASPNETCORE_URLS\s*=\s*'(?<url>https?://[^']+)'",
                    RegexOptions.IgnoreCase);
                if (urlMatch.Success)
                {
                    // listenHost：保存主机地址。
                    string listenHost;
                    // listenPort：保存端口号。
                    int listenPort;
                    if (TryParseListenUrl(urlMatch.Groups["url"].Value, out listenHost, out listenPort))
                    {
                        settings.ListenHost = listenHost;
                        settings.Port = listenPort;
                    }
                }
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("解析启动脚本失败：" + startScript, ex);
            }

            // settings：当前加载或待保存的设置。
            return settings;
        }

        /// <summary>尝试Parse Listen Url；失败时返回失败状态而不抛出预期外异常。</summary>
        private static bool TryParseListenUrl(string value, out string host, out int port)
        {
            host = TrayConstants.DefaultListenHost;
            port = TrayConstants.DefaultPort;
            // match：正则匹配或地址匹配结果。
            var match = Regex.Match(
                value,
                @"^(?<scheme>https?)://(?<host>\[[^\]]+\]|[^/:]+)(?::(?<port>\d+))?",
                RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return false;
            }

            host = match.Groups["host"].Value;
            // portGroup：保存port Group值。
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
