using System;
using System.IO;
using System.Text.Json;

namespace RoomControl.Tray
{
    /// <summary>读取部署目录中的 appsettings 与环境变量配置值，并解析录像目录规则。</summary>
    internal static class TrayDeploymentConfiguration
    {
        /// <summary>读取单个配置值：环境变量优先；否则依次读取 appsettings.json 与 appsettings.Production.json，后者覆盖前者。</summary>
        /// <remarks>解析失败或文件不可读时跳过该文件；JSON 允许注释和尾随逗号。</remarks>
        public static string? ReadValue(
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

        /// <summary>读取部署配置中的录像目录设置：RecordingStorage 节使用 <c>Root</c>，Camera 节使用 <c>RecordingRoot</c>。</summary>
        public static string? ReadRecordingSetting(string installDir, string section)
        {
            var name = section == "Camera" ? "RecordingRoot" : "Root";
            return ReadValue(installDir, section, name, section + "__" + name);
        }

        /// <summary>解析有效录像目录：显式配置优先，其次部署配置，最后回退数据目录下的 recordings。</summary>
        public static string ResolveEffectiveRecordingRoot(TraySettings settings)
        {
            if (!string.IsNullOrWhiteSpace(settings.RecordingRoot)) return Path.GetFullPath(settings.RecordingRoot);
            // 部署配置优先级：RecordingStorage:Root > Camera:RecordingRoot > <数据目录>\recordings。
            var configured = ReadRecordingSetting(settings.InstallDir, "RecordingStorage") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(configured))
                configured = ReadRecordingSetting(settings.InstallDir, "Camera") ?? string.Empty;
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(settings.DataDir, "recordings")
                : Path.GetFullPath(configured.Trim(), settings.InstallDir);
        }

        /// <summary>解析旧版录像目录：优先读取 Camera 配置，否则使用安装目录下的 data/recordings。</summary>
        public static string ResolveLegacyRecordingRoot(TraySettings settings)
        {
            var configured = ReadRecordingSetting(settings.InstallDir, "Camera");
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(settings.InstallDir, "data", "recordings")
                : Path.GetFullPath(configured, settings.InstallDir);
        }

        /// <summary>以不区分大小写方式在 JSON 对象中查找属性。</summary>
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
    }
}
