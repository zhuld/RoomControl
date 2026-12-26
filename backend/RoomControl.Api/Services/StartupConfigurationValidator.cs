using System.Net;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>启动前校验关键配置，避免部署后才在首个请求上暴露配置错误。</summary>
public static class StartupConfigurationValidator
{
    private const string SqliteProvider = "Sqlite";

    /// <summary>发现不可继续启动的配置时抛出带中文原因的异常。</summary>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        // 平台已统一使用 SQLite；旧部署若仍配置 PostgreSQL 等 Provider，直接提示迁移而不是静默忽略。
        var provider = configuration["Database:Provider"];
        if (!string.IsNullOrWhiteSpace(provider) &&
            !string.Equals(provider, SqliteProvider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"已不再支持数据库 Provider「{provider}」；RoomControl 仅使用 SQLite，请删除 Database:Provider 或设置为 {SqliteProvider}。");
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("RoomControl")))
        {
            throw new InvalidOperationException(
                "缺少数据库连接串 ConnectionStrings:RoomControl，请在环境变量或 appsettings 中配置。");
        }

        if (configuration.GetValue<bool>("Authentication:RequireHttps") &&
            configuration.GetValue<bool>("Authentication:AllowInsecureHttp"))
        {
            throw new InvalidOperationException(
                "Authentication:RequireHttps 与 Authentication:AllowInsecureHttp 不能同时启用。");
        }

        _ = ResolveKnownProxies(configuration);

        var timeZoneId = configuration["Site:TimeZoneId"];
        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            !TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId.Trim(), out _))
        {
            throw new InvalidOperationException(
                $"站点时区「{timeZoneId.Trim()}」无效，请检查 Site:TimeZoneId（支持 IANA 或 Windows 时区 ID）。");
        }

        // 生产环境必须由部署配置提供管理员用户名：首次启动要用它创建管理员。
        // 升级安装允许密码为空（数据库已有管理员），因此只强制用户名。
        if (environment.IsProduction() &&
            string.IsNullOrWhiteSpace(configuration["Authentication:AdminUser"]))
        {
            throw new InvalidOperationException(
                "生产环境必须设置 Authentication:AdminUser，用于首次启动时创建管理员账号。");
        }

        _ = MediaMtxConfiguration.GetApiUrl(configuration);
    }

    /// <summary>解析 Data Protection 密钥目录；未配置时落到当前用户的本地应用数据目录。</summary>
    public static string ResolveKeysDirectory(IConfiguration configuration)
    {
        var configured = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveUnderBaseDirectory(configured.Trim(), "密钥目录");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "RoomControl", "keys");
    }

    private static string ResolveUnderBaseDirectory(string configured, string label)
    {
        var fullPath = Path.GetFullPath(configured.Trim());
        var baseDirectory = AppContext.BaseDirectory;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(fullPath, baseDirectory, comparison))
        {
            throw new InvalidOperationException($"{label}必须位于应用程序目录下，禁止指向上级或其他盘符：{configured}");
        }
        return fullPath;
    }

    public static IReadOnlyList<IPAddress> ResolveKnownProxies(IConfiguration configuration)
    {
        var configured = configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
        var proxies = new List<IPAddress>(configured.Length);
        foreach (var value in configured)
        {
            if (!IPAddress.TryParse(value, out var address))
            {
                throw new InvalidOperationException(
                    $"转发代理地址「{value}」无效，请检查 ForwardedHeaders:KnownProxies（必须为 IP 地址）。");
            }

            if (!proxies.Contains(address))
            {
                proxies.Add(address);
            }
        }

        return proxies;
    }

    /// <summary>创建密钥目录并验证可写，失败时给出可操作的错误信息。</summary>
    public static string PrepareKeysDirectory(IConfiguration configuration)
    {
        var path = ResolveKeysDirectory(configuration);
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Data Protection 密钥目录不可写：{path}。请设置 DataProtection:KeysPath 指向可写目录。",
                exception);
        }
    }

}
