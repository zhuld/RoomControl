using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace RoomControl.Tray
{
    /// <summary>读写托盘 JSON 配置文件，并在首次运行时从安装脚本推断初始配置。</summary>
    internal sealed class TraySettingsStore
    {
        /// <summary>创建配置存储；<paramref name="configPath"/> 为空时使用程序目录下的默认配置路径。</summary>
        /// <param name="configPath">来自 <c>--config</c> 的配置文件路径或默认路径。</param>
        public TraySettingsStore(string? configPath)
        {
            ConfigPath = string.IsNullOrWhiteSpace(configPath)
                ? TrayConstants.DefaultConfigPath
                : Path.GetFullPath(configPath);
        }

        /// <summary>当前使用的配置文件绝对路径。</summary>
        public string ConfigPath { get; private set; }

        /// <summary>加载托盘配置；文件不存在或读取失败时尝试从 <c>Start-RoomControl.ps1</c> 推断，仍失败则返回默认配置。</summary>
        /// <returns>已规范化的配置副本。</returns>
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

        /// <summary>规范化并持久化托盘配置。</summary>
        /// <param name="settings">待保存的配置，保存前会被就地规范化。</param>
        /// <returns>写入成功返回 <c>true</c>；失败记录日志并返回 <c>false</c>，此时调用方不应假定配置已落盘。</returns>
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

        /// <summary>序列化配置并原子替换目标文件；无法创建临时文件时退化为原地覆盖。</summary>
        /// <remarks>正常情况下写入同目录 <c>.tmp</c> 后通过 <see cref="File.Replace"/> 替换，避免中断产生半截文件；若程序目录不可写导致创建临时文件被拒绝，则在已存在目标文件时直接覆盖原文件，并在写入失败时尝试恢复原内容。</remarks>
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

        /// <summary>直接覆写已存在的配置文件，失败时用内存备份恢复原内容。</summary>
        /// <remarks>使用独占方式打开并调用 <c>Flush(true)</c> 落盘；若写入失败且恢复也失败，抛出 <see cref="AggregateException"/> 并同时携带两个异常。</remarks>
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

        /// <summary>从同目录的 <c>Start-RoomControl.ps1</c> 推断安装目录、数据目录、监听地址和端口。</summary>
        /// <remarks>仅解析脚本中 <c>ConnectionStrings__RoomControl</c> 的 SQLite 数据源目录和 <c>ASPNETCORE_URLS</c>；脚本缺失或解析失败时保留默认值。</remarks>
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
                // 匹配 ConnectionStrings__RoomControl 中的 SQLite 数据源目录，并还原 PowerShell 转义的单引号。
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
            }
            catch (Exception ex)
            {
                TrayLog.Error("解析启动脚本失败：" + startScript, ex);
            }

            return settings;
        }

        /// <summary>解析 <c>ASPNETCORE_URLS</c> 中的主机与端口；支持 IPv6 方括号写法，缺省端口按 http/https 取 80/443。</summary>
        /// <returns>成功匹配到 http/https 地址返回 <c>true</c>；否则输出默认监听地址与端口并返回 <c>false</c>。</returns>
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
