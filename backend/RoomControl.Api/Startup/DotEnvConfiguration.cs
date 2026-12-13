using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Startup;

/// <summary>
/// 在 Development 环境读取仓库根目录的 .env，使 dotnet run 与 VS Code 调试使用同一份本地凭据。
/// 已存在的环境变量优先，不会覆盖测试宿主或部署配置。
/// </summary>
internal static class DotEnvConfiguration
{
    private const string FileName = ".env";
    private const int MaxParentLevels = 8;

    public static void LoadIfPresent(WebApplicationBuilder builder)
    {
        if (!builder.Environment.IsDevelopment() ||
            string.Equals(builder.Configuration["ROOMCONTROL_SKIP_DOTENV"], "1", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var path = FindFile();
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

    private static string? FindFile()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            for (var level = 0; level <= MaxParentLevels && directory is not null; level++)
            {
                var candidate = Path.Combine(directory.FullName, FileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

    private static Dictionary<string, string?> Parse(string path)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var lines = File.ReadAllLines(path);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = index == 0 ? lines[index].TrimStart('\uFEFF').Trim() : lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf('=');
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
