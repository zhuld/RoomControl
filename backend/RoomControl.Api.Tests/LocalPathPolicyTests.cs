using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class LocalPathPolicyTests
{
    [Fact]
    public void IsAllowed_AllowsApplicationAndDataDirectoriesOnly()
    {
        var dataDirectory = Path.Combine(Path.GetTempPath(), $"roomcontrol-data-{Guid.NewGuid():N}");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:RoomControl"] = $"Data Source={Path.Combine(dataDirectory, "roomcontrol.db")}"
            })
            .Build();

        Assert.True(LocalPathPolicy.IsAllowed(configuration, Path.Combine(AppContext.BaseDirectory, "keys")));
        Assert.True(LocalPathPolicy.IsAllowed(configuration, Path.Combine(dataDirectory, "keys")));
        Assert.True(LocalPathPolicy.IsAllowed(configuration, Path.Combine(dataDirectory, "backups")));
        Assert.False(LocalPathPolicy.IsAllowed(
            configuration, Path.Combine(Path.GetTempPath(), $"roomcontrol-outside-{Guid.NewGuid():N}")));
        Assert.False(LocalPathPolicy.IsAllowed(
            configuration, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "roomcontrol-keys"))));
    }
}
