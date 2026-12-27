using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;
using RoomControl.Api.Startup;

namespace RoomControl.Api.Tests;

public sealed class DatabaseInitializationConfigurationTests
{
    [Fact]
    public void InitDatabaseMode_OverridesEarlierRemoteSources()
    {
        var configuration = new ConfigurationBuilder();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MediaHost:Mode"] = MediaHostConfiguration.Remote,
            ["ControllerGateway:Mode"] = ControllerGatewayConfiguration.Remote
        });

        RoomControlServiceRegistration.ApplyDatabaseInitializationMode(configuration);
        var built = configuration.Build();

        Assert.False(MediaHostConfiguration.IsRemote(built));
        Assert.False(ControllerGatewayConfiguration.IsRemote(built));
    }
}
