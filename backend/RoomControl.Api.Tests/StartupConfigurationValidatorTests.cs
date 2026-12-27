using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证启动配置校验在部署前拦截明显错误，同时保持开发环境可用。</summary>
public sealed class StartupConfigurationValidatorTests
{
    /// <summary>验证_Rejects Missing Connection String是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsMissingConnectionString()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(("Database:Provider", "Sqlite"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("ConnectionStrings:RoomControl", error.Message);
    }

    /// <summary>验证_Rejects Non Sqlite Provider是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsNonSqliteProvider()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("Database:Provider", "PostgreSQL"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("PostgreSQL", error.Message);
        Assert.Contains("SQLite", error.Message);
    }

    /// <summary>验证_Rejects Production Without Admin User是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsProductionWithoutAdminUser()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("Authentication:AdminUser", error.Message);
    }

    /// <summary>验证_Rejects Conflicting Https Settings是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsConflictingHttpsSettings()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Authentication:AdminUser", "admin"),
            ("Authentication:RequireHttps", "true"),
            ("Authentication:AllowInsecureHttp", "true"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("RequireHttps", error.Message);
        Assert.Contains("AllowInsecureHttp", error.Message);
    }

    /// <summary>执行解析或确定Known Proxies_Parses And Deduplicates Configured Addresses处理。</summary>
    [Fact]
    public void ResolveKnownProxies_ParsesAndDeduplicatesConfiguredAddresses()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("ForwardedHeaders:KnownProxies:0", "127.0.0.2"),
            ("ForwardedHeaders:KnownProxies:1", "127.0.0.2"),
            ("ForwardedHeaders:KnownProxies:2", "::1"));

        // proxies：保存proxies值。
        var proxies = StartupConfigurationValidator.ResolveKnownProxies(configuration);

        Assert.Equal(new[] { IPAddress.Parse("127.0.0.2"), IPAddress.IPv6Loopback }, proxies);
    }

    /// <summary>验证_Rejects Invalid Forwarded Proxy Address是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsInvalidForwardedProxyAddress()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Authentication:AdminUser", "admin"),
            ("ForwardedHeaders:KnownProxies:0", "proxy.example.com"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("ForwardedHeaders:KnownProxies", error.Message);
    }

    /// <summary>验证_Allows Development Without Admin User是否满足约束。</summary>
    [Fact]
    public void Validate_AllowsDevelopmentWithoutAdminUser()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Camera:MediaMtxApiUrl", "http://127.0.0.1:9997"));

        StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Development"));
    }

    /// <summary>验证_Rejects Missing Media Mtx Api Url是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsMissingMediaMtxApiUrl()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Development")));

        Assert.Contains("Camera:MediaMtxApiUrl", error.Message);
    }

    [Theory]
    /// <summary>验证_Rejects Invalid Media Mtx Api Url是否满足约束。</summary>
    [InlineData("ftp://mediamtx.example.com")]
    /// <summary>验证_Rejects Invalid Media Mtx Api Url是否满足约束。</summary>
    [InlineData("http://mediamtx.example.com/api?key=value")]
    public void Validate_RejectsInvalidMediaMtxApiUrl(string apiUrl)
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Camera:MediaMtxApiUrl", apiUrl));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Development")));

        Assert.Contains("Camera:MediaMtxApiUrl", error.Message);
    }

    [Fact]
    public void ValidateControllerGateway_AllowsAuthenticatedLoopbackHttp()
    {
        var configuration = BuildConfiguration(
            ("ControllerGateway:Mode", "Remote"),
            ("ControllerGateway:Endpoint", "http://127.0.0.1:5091"),
            ("ControllerGateway:SharedKey", new string('k', 32)));

        StartupConfigurationValidator.ValidateControllerGateway(configuration);
    }

    [Fact]
    public void ValidateControllerGateway_RejectsRemoteHttpEndpoint()
    {
        var configuration = BuildConfiguration(
            ("ControllerGateway:Mode", "Remote"),
            ("ControllerGateway:Endpoint", "http://gateway.example.com:5091"),
            ("ControllerGateway:SharedKey", new string('k', 32)));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.ValidateControllerGateway(configuration));

        Assert.Contains("必须使用 HTTPS", error.Message);
    }

    [Fact]
    public void ValidateControllerGateway_RejectsShortSharedKey()
    {
        var configuration = BuildConfiguration(
            ("ControllerGateway:Mode", "Remote"),
            ("ControllerGateway:Endpoint", "http://localhost:5091"),
            ("ControllerGateway:SharedKey", "short"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.ValidateControllerGateway(configuration));

        Assert.Contains("32 个 UTF-8 字节", error.Message);
    }

    /// <summary>验证_Rejects Unknown Site Time Zone是否满足约束。</summary>
    [Fact]
    public void Validate_RejectsUnknownSiteTimeZone()
    {
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Authentication:AdminUser", "admin"),
            ("Site:TimeZoneId", "Not/A-TimeZone"));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("Site:TimeZoneId", error.Message);
    }

    /// <summary>执行解析或确定Keys Directory_Uses Configured Path处理。</summary>
    [Fact]
    public void ResolveKeysDirectory_UsesConfiguredPath()
    {
        // expected：保存expected值。
        var expected = Path.Combine(AppContext.BaseDirectory, "roomcontrol-keys");
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(("DataProtection:KeysPath", expected));

        Assert.Equal(Path.GetFullPath(expected), StartupConfigurationValidator.ResolveKeysDirectory(configuration));
    }

    [Fact]
    public void ResolveKeysDirectory_AllowsDataDirectoryBesideApplicationDirectory()
    {
        var dataDirectory = Path.Combine(Path.GetTempPath(), $"roomcontrol-keys-{Guid.NewGuid():N}");
        var keys = Path.Combine(dataDirectory, "keys");
        var configuration = BuildConfiguration(
            ("ConnectionStrings:RoomControl", $"Data Source={Path.Combine(dataDirectory, "roomcontrol.db")}"),
            ("DataProtection:KeysPath", keys));

        Assert.Equal(Path.GetFullPath(keys), StartupConfigurationValidator.ResolveKeysDirectory(configuration));
    }

    /// <summary>执行解析或确定Keys Directory_Rejects Path Outside Base Directory处理。</summary>
    [Fact]
    public void ResolveKeysDirectory_RejectsPathOutsideBaseDirectory()
    {
        // outside：保存outside值。
        var outside = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "roomcontrol-keys"));
        // configuration：保存configuration值。
        var configuration = BuildConfiguration(("DataProtection:KeysPath", outside));

        Assert.Throws<InvalidOperationException>(() => StartupConfigurationValidator.ResolveKeysDirectory(configuration));
    }

    /// <summary>执行构造Configuration处理。</summary>
    private static IConfiguration BuildConfiguration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(item => new KeyValuePair<string, string?>(item.Key, item.Value)))
            .Build();

    /// <summary>表示Fake Environment相关的数据和职责。</summary>
    /// <summary>执行Fake Environment的具体处理。</summary>
    private sealed class FakeEnvironment(string environmentName) : IHostEnvironment
    {
        /// <summary>获取或设置EnvironmentName的当前值。</summary>
        public string EnvironmentName { get; set; } = environmentName;
        /// <summary>获取或设置ApplicationName的当前值。</summary>
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        /// <summary>获取或设置ContentRootPath的当前值。</summary>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        /// <summary>获取或设置ContentRootFileProvider的当前值。</summary>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
