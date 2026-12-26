using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证启动配置校验在部署前拦截明显错误，同时保持开发环境可用。</summary>
public sealed class StartupConfigurationValidatorTests
{
    [Fact]
    public void Validate_RejectsMissingConnectionString()
    {
        var configuration = BuildConfiguration(("Database:Provider", "Sqlite"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("ConnectionStrings:RoomControl", error.Message);
    }

    [Fact]
    public void Validate_RejectsNonSqliteProvider()
    {
        var configuration = BuildConfiguration(
            ("Database:Provider", "PostgreSQL"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("PostgreSQL", error.Message);
        Assert.Contains("SQLite", error.Message);
    }

    [Fact]
    public void Validate_RejectsProductionWithoutAdminUser()
    {
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("Authentication:AdminUser", error.Message);
    }

    [Fact]
    public void Validate_RejectsConflictingHttpsSettings()
    {
        var configuration = BuildConfiguration(
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Authentication:AdminUser", "admin"),
            ("Authentication:RequireHttps", "true"),
            ("Authentication:AllowInsecureHttp", "true"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("RequireHttps", error.Message);
        Assert.Contains("AllowInsecureHttp", error.Message);
    }

    [Fact]
    public void ResolveKnownProxies_ParsesAndDeduplicatesConfiguredAddresses()
    {
        var configuration = BuildConfiguration(
            ("ForwardedHeaders:KnownProxies:0", "127.0.0.2"),
            ("ForwardedHeaders:KnownProxies:1", "127.0.0.2"),
            ("ForwardedHeaders:KnownProxies:2", "::1"));

        var proxies = StartupConfigurationValidator.ResolveKnownProxies(configuration);

        Assert.Equal(new[] { IPAddress.Parse("127.0.0.2"), IPAddress.IPv6Loopback }, proxies);
    }

    [Fact]
    public void Validate_RejectsInvalidForwardedProxyAddress()
    {
        var configuration = BuildConfiguration(
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Authentication:AdminUser", "admin"),
            ("ForwardedHeaders:KnownProxies:0", "proxy.example.com"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("ForwardedHeaders:KnownProxies", error.Message);
    }

    [Fact]
    public void Validate_AllowsDevelopmentWithoutAdminUser()
    {
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Camera:MediaMtxApiUrl", "http://127.0.0.1:9997"));

        StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Development"));
    }

    [Fact]
    public void Validate_RejectsMissingMediaMtxApiUrl()
    {
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Development")));

        Assert.Contains("Camera:MediaMtxApiUrl", error.Message);
    }

    [Theory]
    [InlineData("ftp://mediamtx.example.com")]
    [InlineData("http://mediamtx.example.com/api?key=value")]
    public void Validate_RejectsInvalidMediaMtxApiUrl(string apiUrl)
    {
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Camera:MediaMtxApiUrl", apiUrl));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Development")));

        Assert.Contains("Camera:MediaMtxApiUrl", error.Message);
    }

    [Fact]
    public void Validate_RejectsUnknownSiteTimeZone()
    {
        var configuration = BuildConfiguration(
            ("Database:Provider", "Sqlite"),
            ("ConnectionStrings:RoomControl", "Data Source=test.db"),
            ("Authentication:AdminUser", "admin"),
            ("Site:TimeZoneId", "Not/A-TimeZone"));

        var error = Assert.Throws<InvalidOperationException>(
            () => StartupConfigurationValidator.Validate(configuration, new FakeEnvironment("Production")));

        Assert.Contains("Site:TimeZoneId", error.Message);
    }

    [Fact]
    public void ResolveKeysDirectory_UsesConfiguredPath()
    {
        var expected = Path.Combine(AppContext.BaseDirectory, "roomcontrol-keys");
        var configuration = BuildConfiguration(("DataProtection:KeysPath", expected));

        Assert.Equal(Path.GetFullPath(expected), StartupConfigurationValidator.ResolveKeysDirectory(configuration));
    }

    [Fact]
    public void ResolveKeysDirectory_RejectsPathOutsideBaseDirectory()
    {
        var outside = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "roomcontrol-keys"));
        var configuration = BuildConfiguration(("DataProtection:KeysPath", outside));

        Assert.Throws<InvalidOperationException>(() => StartupConfigurationValidator.ResolveKeysDirectory(configuration));
    }

    private static IConfiguration BuildConfiguration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(item => new KeyValuePair<string, string?>(item.Key, item.Value)))
            .Build();

    private sealed class FakeEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
