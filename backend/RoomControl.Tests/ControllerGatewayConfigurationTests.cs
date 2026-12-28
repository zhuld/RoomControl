using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class ControllerGatewayConfigurationTests
{
    [Fact]
    public void Validate_DefaultsToRemoteAndRequiresSharedKey()
    {
        var configuration = Build();

        var error = Assert.Throws<InvalidOperationException>(() => ControllerGatewayConfiguration.Validate(configuration));

        Assert.True(ControllerGatewayConfiguration.IsRemote(configuration));
        Assert.Contains("ControllerGateway:SharedKey", error.Message);
    }

    [Fact]
    public void Validate_AllowsDefaultRemoteEndpointWithSharedKey()
    {
        var configuration = Build(("ControllerGateway:SharedKey", new string('k', 32)));

        ControllerGatewayConfiguration.Validate(configuration);

        Assert.Equal(
            new Uri(ControllerGatewayConfiguration.DefaultEndpoint),
            ControllerGatewayConfiguration.ResolveEndpoint(configuration));
    }

    [Fact]
    public void Validate_AllowsInProcessWithoutSharedKey()
    {
        var configuration = Build(("ControllerGateway:Mode", "InProcess"));

        ControllerGatewayConfiguration.Validate(configuration);

        Assert.False(ControllerGatewayConfiguration.IsRemote(configuration));
    }

    [Fact]
    public void Validate_RejectsUnknownMode()
    {
        var configuration = Build(("ControllerGateway:Mode", "External"));

        var error = Assert.Throws<InvalidOperationException>(() => ControllerGatewayConfiguration.Validate(configuration));

        Assert.Contains("ControllerGateway:Mode", error.Message);
    }

    private static IConfiguration Build(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value))
            .Build();
}
