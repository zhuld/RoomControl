using System.Net;
using System.Text;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>启动前校验关键配置，避免部署后才在首个请求上暴露配置错误。</summary>
public static class StartupConfigurationValidator
{
    /// <summary>编译时常量；初始化值为 "Sqlite"。</summary>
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

        // timeZoneId：time Zone Id唯一标识。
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

    /// <summary>校验独立 CIP 网关模式的地址与服务间凭据。</summary>
    public static void ValidateControllerGateway(IConfiguration configuration)
    {
        var mode = configuration["ControllerGateway:Mode"];
        if (string.IsNullOrWhiteSpace(mode) ||
            string.Equals(mode, "InProcess", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.Equals(mode, "Remote", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"ControllerGateway:Mode「{mode}」无效；支持 InProcess 或 Remote。");
        }

        var endpoint = configuration["ControllerGateway:Endpoint"];
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) ||
            (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "远程网关模式必须配置有效的 HTTP(S) ControllerGateway:Endpoint。");
        }

        if (endpointUri.Scheme == Uri.UriSchemeHttp &&
            !string.Equals(endpointUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(endpointUri.Host, out var address) || !IPAddress.IsLoopback(address)))
        {
            throw new InvalidOperationException(
                "远程网关使用 HTTP 时只能连接 loopback 地址；跨主机部署必须使用 HTTPS。");
        }

        var sharedKey = configuration["ControllerGateway:SharedKey"];
        if (string.IsNullOrWhiteSpace(sharedKey) || Encoding.UTF8.GetByteCount(sharedKey) < 32)
        {
            throw new InvalidOperationException(
                "远程网关模式必须配置至少包含 32 个 UTF-8 字节的 ControllerGateway:SharedKey。");
        }
    }

    /// <summary>解析 Data Protection 密钥目录；未配置时落到当前用户的本地应用数据目录。</summary>
    public static string ResolveKeysDirectory(IConfiguration configuration)
    {
        // configured：从配置中读取的值。
        var configured = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveUnderBaseDirectory(configured.Trim(), "密钥目录");
        }

        // localAppData：保存local App Data值。
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "RoomControl", "keys");
    }

    /// <summary>执行解析或确定Under Base Directory处理。</summary>
    private static string ResolveUnderBaseDirectory(string configured, string label)
    {
        // fullPath：规范化后的完整路径。
        var fullPath = Path.GetFullPath(configured.Trim());
        // baseDirectory：保存base Directory值。
        var baseDirectory = AppContext.BaseDirectory;
        // comparison：保存comparison值。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(fullPath, baseDirectory, comparison))
        {
            throw new InvalidOperationException($"{label}必须位于应用程序目录下，禁止指向上级或其他盘符：{configured}");
        }
        // fullPath：规范化后的完整路径。
        return fullPath;
    }

    /// <summary>执行解析或确定Known Proxies处理。</summary>
    public static IReadOnlyList<IPAddress> ResolveKnownProxies(IConfiguration configuration)
    {
        // configured：从配置中读取的值。
        var configured = configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
        // proxies：保存proxies值。
        var proxies = new List<IPAddress>(configured.Length);
        // value：当前循环迭代出的元素。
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

        // proxies：保存proxies值。
        return proxies;
    }

    /// <summary>创建密钥目录并验证可写，失败时给出可操作的错误信息。</summary>
    public static string PrepareKeysDirectory(IConfiguration configuration)
    {
        // path：文件或资源的完整路径。
        var path = ResolveKeysDirectory(configuration);
        try
        {
            Directory.CreateDirectory(path);
            // probe：保存probe值。
            var probe = Path.Combine(path, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            // path：文件或资源的完整路径。
            return path;
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Data Protection 密钥目录不可写：{path}。请设置 DataProtection:KeysPath 指向可写目录。",
                exception);
        }
    }

}
