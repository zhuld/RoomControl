using System.Net;
using System.Text;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>启动前校验关键配置，避免部署后才在首个请求上暴露配置错误。</summary>
public static class StartupConfigurationValidator
{
    /// <summary>唯一支持的数据库 Provider 名称；残留其他配置值会在启动时报错。</summary>
    private const string SqliteProvider = "Sqlite";

    /// <summary>发现不可继续启动的配置时抛出带中文原因的异常。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <param name="environment">宿主环境，用于区分生产环境的额外约束。</param>
    /// <exception cref="InvalidOperationException">关键配置缺失、冲突或格式非法时抛出。</exception>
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

        // 主数据库连接串缺失时无法初始化数据库，必须在启动阶段报错。
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("RoomControl")))
        {
            throw new InvalidOperationException(
                "缺少数据库连接串 ConnectionStrings:RoomControl，请在环境变量或 appsettings 中配置。");
        }

        // 两个 HTTPS 开关语义互斥，同时启用以防安全策略自相矛盾。
        if (configuration.GetValue<bool>("Authentication:RequireHttps") &&
            configuration.GetValue<bool>("Authentication:AllowInsecureHttp"))
        {
            throw new InvalidOperationException(
                "Authentication:RequireHttps 与 Authentication:AllowInsecureHttp 不能同时启用。");
        }

        // 提前校验转发代理地址格式，避免运行到首次请求才失败。
        _ = ResolveKnownProxies(configuration);

        // 站点时区必须可在系统时区库中解析，避免首次调度或导入时间时失败。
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

        // 校验 MediaMTX API 地址配置格式。
        _ = MediaMtxConfiguration.GetApiUrl(configuration);
    }

    /// <summary>校验独立 CIP 网关模式的地址与服务间凭据。</summary>
    /// <param name="configuration">应用配置。</param>
    public static void ValidateControllerGateway(IConfiguration configuration) =>
        ControllerGatewayConfiguration.Validate(configuration);

    /// <summary>解析 Data Protection 密钥目录；未配置时落到当前用户的本地应用数据目录。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>规范化后的密钥目录绝对路径。</returns>
    public static string ResolveKeysDirectory(IConfiguration configuration)
    {
        // 显式配置时仅允许位于应用目录或数据库数据目录内，防止路径穿越。
        var configured = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveUnderAllowedDirectory(configuration, configured.Trim(), "密钥目录");
        }

        // 默认落到当前用户 LocalApplicationData 下的 RoomControl/keys。
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "RoomControl", "keys");
    }

    /// <summary>解析路径并限制其位于应用程序目录或数据目录内。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <param name="configured">配置中填写的路径。</param>
    /// <param name="label">错误消息中的路径用途名称。</param>
    /// <returns>规范化后的绝对路径。</returns>
    /// <exception cref="InvalidOperationException">路径超出允许目录时抛出。</exception>
    private static string ResolveUnderAllowedDirectory(IConfiguration configuration, string configured, string label)
    {
        // 先规范化绝对路径再交给 LocalPathPolicy 检查目录边界，避免 ../ 或跨盘符绕过。
        var fullPath = Path.GetFullPath(configured.Trim());
        if (!LocalPathPolicy.IsAllowed(configuration, fullPath))
        {
            throw new InvalidOperationException(
                $"{label}必须位于应用程序目录或数据目录下，禁止指向上级或其他盘符：{configured}");
        }
        return fullPath;
    }

    /// <summary>解析并校验 ForwardedHeaders:KnownProxies 中的 IP 地址列表，去重后返回。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>去重后的可信代理 IP 列表；未配置时为空列表。</returns>
    /// <exception cref="InvalidOperationException">存在无法解析的 IP 地址时抛出。</exception>
    public static IReadOnlyList<IPAddress> ResolveKnownProxies(IConfiguration configuration)
    {
        // 仅接受合法 IP 地址；配置数组缺失时视为空列表。
        var configured = configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
        var proxies = new List<IPAddress>(configured.Length);
        // 保持配置顺序并去重，避免重复代理影响转发头解析。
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
    /// <param name="configuration">应用配置。</param>
    /// <returns>已创建且验证可写的密钥目录绝对路径。</returns>
    /// <exception cref="InvalidOperationException">目录不可创建或不可写时抛出。</exception>
    public static string PrepareKeysDirectory(IConfiguration configuration)
    {
        // 解析配置路径（含允许目录白名单校验）。
        var path = ResolveKeysDirectory(configuration);
        try
        {
            Directory.CreateDirectory(path);
            // 创建随机探测文件并立即删除，验证目录真实可写而非仅存在。
            var probe = Path.Combine(path, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return path;
        }
        // 目录创建或写入失败时转换为可操作的中文启动错误。
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Data Protection 密钥目录不可写：{path}。请设置 DataProtection:KeysPath 指向可写目录。",
                exception);
        }
    }

}
