using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using System.Text.Json;

namespace RoomControl.Tests;

public sealed class MicroserviceConfigurationTests
{
    [Fact]
    public void RealtimeHost_RemoteMode_RequiresValidEndpointAndKey()
    {
        var key = new string('k', 32);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RealtimeHost:Mode"] = "Remote",
                ["RealtimeHost:Endpoint"] = "http://127.0.0.1:5093",
                ["RealtimeHost:SharedKey"] = key
            })
            .Build();

        Assert.True(RealtimeHostConfiguration.IsRemote(configuration));
        Assert.Equal("http://127.0.0.1:5093/", RealtimeHostConfiguration.ResolveEndpoint(configuration).ToString());
        Assert.Equal(key, RealtimeHostConfiguration.ResolveKey(configuration));
    }

    [Fact]
    public void SchedulerHost_RemoteMode_RequiresValidEndpointAndKey()
    {
        var key = new string('s', 32);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SchedulerHost:Mode"] = "Remote",
                ["SchedulerHost:Endpoint"] = "http://127.0.0.1:5094",
                ["SchedulerHost:SharedKey"] = key
            })
            .Build();

        Assert.True(SchedulerHostConfiguration.IsRemote(configuration));
        Assert.Equal("http://127.0.0.1:5094/", SchedulerHostConfiguration.ResolveEndpoint(configuration).ToString());
        Assert.Equal(key, SchedulerHostConfiguration.ResolveKey(configuration));
    }

    [Fact]
    public void HostModes_DefaultToInProcess()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.False(RealtimeHostConfiguration.IsRemote(configuration));
        Assert.False(SchedulerHostConfiguration.IsRemote(configuration));
    }

    [Theory]
    [InlineData("http://192.168.1.10:5093")]
    [InlineData("http://localhost:5093/path")]
    [InlineData("https://user:password@example.com")]
    public void RealtimeHost_RejectsUnsafeEndpoints(string endpoint)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RealtimeHost:Endpoint"] = endpoint })
            .Build();

        Assert.Throws<InvalidOperationException>(() => RealtimeHostConfiguration.ResolveEndpoint(configuration));
    }

    [Fact]
    public void InternalHttpSecurity_ReportsShortKeyLength()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => InternalHttpSecurity.ValidateSharedKey("too-short", "RealtimeHost:SharedKey"));

        Assert.Contains("当前值为 9 字节", exception.Message);
    }

    [Theory]
    [InlineData("Realtime")]
    [InlineData("Scheduler")]
    public void DevelopmentHostProfile_LoadsMatchingApiSharedKey(string host)
    {
        var backend = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var project = $"RoomControl.{host}.Host";
        using var launch = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(backend, project, "Properties", "launchSettings.json")));
        var environment = launch.RootElement.GetProperty("profiles").GetProperty(project)
            .GetProperty("environmentVariables").GetProperty("ASPNETCORE_ENVIRONMENT").GetString();
        Assert.Equal("Development", environment);

        using var api = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(backend, "RoomControl.Api", "appsettings.Development.json")));
        using var service = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(backend, project, "appsettings.Development.json")));
        var section = $"{host}Host";
        var apiKey = api.RootElement.GetProperty(section).GetProperty("SharedKey").GetString();
        var hostKey = service.RootElement.GetProperty(section).GetProperty("SharedKey").GetString();
        Assert.Equal(apiKey, hostKey);
        InternalHttpSecurity.ValidateSharedKey(hostKey, $"{section}:SharedKey");
    }
}
