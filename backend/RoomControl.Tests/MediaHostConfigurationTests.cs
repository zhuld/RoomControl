using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class MediaHostConfigurationTests
{
    [Fact]
    public void Validate_DefaultsToRemoteAndRequiresSharedKey()
    {
        var configuration = Build();

        var error = Assert.Throws<InvalidOperationException>(() => MediaHostConfiguration.Validate(configuration));

        Assert.True(MediaHostConfiguration.IsRemote(configuration));
        Assert.Contains("MediaHost:SharedKey", error.Message);
    }

    [Fact]
    public void Validate_AllowsDefaultRemoteEndpointWithSharedKey()
    {
        var configuration = Build(("MediaHost:SharedKey", new string('k', 32)));

        MediaHostConfiguration.Validate(configuration);

        Assert.Equal(
            new Uri(MediaHostConfiguration.DefaultEndpoint),
            MediaHostConfiguration.ResolveEndpoint(configuration));
    }

    [Fact]
    public void Validate_AllowsInProcessWithoutSharedKey()
    {
        var configuration = Build(("MediaHost:Mode", "InProcess"));

        MediaHostConfiguration.Validate(configuration);

        Assert.False(MediaHostConfiguration.IsRemote(configuration));
    }

    [Fact]
    public void Validate_RejectsUnknownMode()
    {
        var configuration = Build(("MediaHost:Mode", "External"));

        var error = Assert.Throws<InvalidOperationException>(() => MediaHostConfiguration.Validate(configuration));

        Assert.Contains("MediaHost:Mode", error.Message);
    }

    [Fact]
    public void ResolveEndpoint_RejectsNonLoopbackHttp()
    {
        var configuration = Build(("MediaHost:Endpoint", "http://media.example.com:5092"));

        var error = Assert.Throws<InvalidOperationException>(
            () => MediaHostConfiguration.ResolveEndpoint(configuration));

        Assert.Contains("loopback", error.Message);
    }

    private static IConfiguration Build(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value))
            .Build();
}
