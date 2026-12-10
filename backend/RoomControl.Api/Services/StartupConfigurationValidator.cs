namespace RoomControl.Api.Services;

/// <summary>启动前校验关键配置，避免部署后才在首个请求上暴露配置错误。</summary>
public static class StartupConfigurationValidator
{
    private const string SqliteProvider = "Sqlite";
    private const string PostgreSqlProvider = "PostgreSQL";

    /// <summary>发现不可继续启动的配置时抛出带中文原因的异常。</summary>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var provider = configuration["Database:Provider"] ?? PostgreSqlProvider;
        if (!IsSupportedProvider(provider))
        {
            throw new InvalidOperationException(
                $"不支持的数据库 Provider「{provider}」，可选值为 {SqliteProvider} 或 {PostgreSqlProvider}。");
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("RoomControl")))
        {
            throw new InvalidOperationException(
                "缺少数据库连接串 ConnectionStrings:RoomControl，请在环境变量或 appsettings 中配置。");
        }

        // 生产环境必须由部署配置提供管理员用户名：首次启动要用它创建管理员。
        // 升级安装允许密码为空（数据库已有管理员），因此只强制用户名。
        if (environment.IsProduction() &&
            string.IsNullOrWhiteSpace(configuration["Authentication:AdminUser"]))
        {
            throw new InvalidOperationException(
                "生产环境必须设置 Authentication:AdminUser，用于首次启动时创建管理员账号。");
        }
    }

    /// <summary>解析 Data Protection 密钥目录；未配置时落到当前用户的本地应用数据目录。</summary>
    public static string ResolveKeysDirectory(IConfiguration configuration)
    {
        var configured = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured.Trim());
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "RoomControl", "keys");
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

    private static bool IsSupportedProvider(string provider) =>
        string.Equals(provider, SqliteProvider, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, PostgreSqlProvider, StringComparison.OrdinalIgnoreCase);
}
