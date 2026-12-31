using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace RoomControl.Gateway;

/// <summary>
/// 在 Development 环境读取仓库根目录的 .env，使 dotnet run 与 VS Code 调试使用同一份本地凭据。
/// 已存在的环境变量优先，不会覆盖测试宿主或部署配置。
/// </summary>
public static class DotEnvConfiguration
{
    /// <summary>本地环境变量文件名。</summary>
    private const string FileName = ".env";
    /// <summary>从起始目录向上查找 .env 时允许遍历的最大父目录层数。</summary>
    private const int MaxParentLevels = 8;

    /// <summary>
    /// 仅在 Development 环境且未设置 ROOMCONTROL_SKIP_DOTENV=1 时加载 .env；
    /// 已存在的环境变量优先，不会覆盖部署或测试宿主注入的配置。
    /// </summary>
    public static void LoadIfPresent(WebApplicationBuilder builder)
    {
        if (!builder.Environment.IsDevelopment() ||
            string.Equals(builder.Configuration["ROOMCONTROL_SKIP_DOTENV"], "1", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var path = FindFile(builder.Environment.ContentRootPath);
        if (path is null)
        {
            return;
        }

        var values = Parse(path);
        if (values.Count == 0)
        {
            return;
        }

        // 与 VS Code 的 envFile 行为一致：环境变量优先，.env 只补充缺失项。
        var environment = Environment.GetEnvironmentVariables();
        foreach (var key in values.Keys.ToArray())
        {
            if (environment.Contains(key))
            {
                values.Remove(key);
            }
        }

        // .env 使用环境变量风格的 __ 分隔；内存配置源需要 : 才能映射到配置节。
        var configurationValues = values.ToDictionary(
            pair => pair.Key.Replace("__", ":", StringComparison.Ordinal),
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        builder.Configuration.AddInMemoryCollection(configurationValues);
    }

    /// <summary>从当前工作目录与应用基目录分别向上查找仓库/内容根目录内的 .env 文件。</summary>
    private static string? FindFile(string contentRootPath)
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            for (var level = 0; level <= MaxParentLevels && directory is not null; level++)
            {
                var candidate = Path.Combine(directory.FullName, FileName);
                // 只接受内容根目录或包含 .git 的仓库根目录中的 .env，避免误加载任意可写上级目录中的配置文件。
                var isTrustedDirectory =
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.FullName)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentRootPath)),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                    Directory.Exists(Path.Combine(directory.FullName, ".git")) ||
                    File.Exists(Path.Combine(directory.FullName, ".git"));
                if (isTrustedDirectory && File.Exists(candidate))
                {
                    return candidate;
                }

                // 当前层未找到时继续向父目录查找。
                directory = directory.Parent;
            }
        }

        return null;
    }

    /// <summary>解析 .env 文本：忽略空行与 # 注释，支持 export 前缀及成对引号包裹的值。</summary>
    private static Dictionary<string, string?> Parse(string path)
    {
        // 键大小写不敏感；同名键后出现的值覆盖先前的值。
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var lines = File.ReadAllLines(path);
        for (var index = 0; index < lines.Length; index++)
        {
            // 首行需额外去除 UTF-8 BOM，其余行去除首尾空白。
            var line = index == 0 ? lines[index].TrimStart('\uFEFF').Trim() : lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf('=');
            // 没有 '=' 或键为空的行不是有效赋值，直接跳过。
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            if (key.StartsWith("export ", StringComparison.Ordinal))
            {
                key = key[7..].Trim();
            }
            if (key.Length == 0)
            {
                continue;
            }

            var value = line[(separator + 1)..].Trim();
            // 仅当首尾是同一类引号且长度至少为 2 时去掉包裹引号。
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            values[key] = value;
        }

        return values;
    }
}
