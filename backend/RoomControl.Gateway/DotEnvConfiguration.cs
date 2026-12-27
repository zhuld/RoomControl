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
    /// <summary>编译时常量；初始化值为 ".env"。</summary>
    private const string FileName = ".env";
    /// <summary>编译时常量；初始化值为 8。</summary>
    private const int MaxParentLevels = 8;

    /// <summary>加载If Present。</summary>
    public static void LoadIfPresent(WebApplicationBuilder builder)
    {
        if (!builder.Environment.IsDevelopment() ||
            string.Equals(builder.Configuration["ROOMCONTROL_SKIP_DOTENV"], "1", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // path：文件或资源的完整路径。
        var path = FindFile();
        if (path is null)
        {
            return;
        }

        // values：保存values值。
        var values = Parse(path);
        if (values.Count == 0)
        {
            return;
        }

        // 与 VS Code 的 envFile 行为一致：环境变量优先，.env 只补充缺失项。
        var environment = Environment.GetEnvironmentVariables();
        // key：当前循环迭代出的元素。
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

    /// <summary>查找File。</summary>
    private static string? FindFile()
    {
        // start：当前循环迭代出的元素。
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            // directory：新创建的 本次使用的目录。
            var directory = new DirectoryInfo(start);
            // level：循环使用的局部状态或迭代变量。
            for (var level = 0; level <= MaxParentLevels && directory is not null; level++)
            {
                // candidate：待验证或选择的候选值。
                var candidate = Path.Combine(directory.FullName, FileName);
                if (File.Exists(candidate))
                {
                    // candidate：待验证或选择的候选值。
                    return candidate;
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

    private static Dictionary<string, string?> Parse(string path)
    {
        // values：保存values值。
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // lines：保存lines值。
        var lines = File.ReadAllLines(path);
        // index：循环使用的局部状态或迭代变量。
        for (var index = 0; index < lines.Length; index++)
        {
            // line：保存line值。
            var line = index == 0 ? lines[index].TrimStart('\uFEFF').Trim() : lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // separator：保存separator值。
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            // key：用于查找、加密或签名的键。
            var key = line[..separator].Trim();
            if (key.StartsWith("export ", StringComparison.Ordinal))
            {
                key = key[7..].Trim();
            }
            if (key.Length == 0)
            {
                continue;
            }

            // value：经判断或转换后的单个值。
            var value = line[(separator + 1)..].Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            values[key] = value;
        }

        // values：保存values值。
        return values;
    }
}
