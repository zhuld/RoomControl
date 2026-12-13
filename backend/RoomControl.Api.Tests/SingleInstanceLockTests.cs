using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证同一数据库只允许一个进程持有实例锁。</summary>
public sealed class SingleInstanceLockTests
{
    [Fact]
    public void SecondAcquireForSameDatabaseFailsUntilFirstIsDisposed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "roomcontrol-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "roomcontrol.db");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:RoomControl"] = $"Data Source={databasePath}"
            })
            .Build();

        try
        {
            using (SingleInstanceLock.Acquire(configuration))
            {
                Assert.True(File.Exists(databasePath + ".lock"));
                var exception = Assert.Throws<InvalidOperationException>(() => SingleInstanceLock.Acquire(configuration));
                Assert.Contains("另一个 RoomControl 实例", exception.Message);
            }

            using var reacquired = SingleInstanceLock.Acquire(configuration);
            Assert.NotNull(reacquired);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DisabledSingleInstanceAllowsMultipleAcquires()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SingleInstance:Enabled"] = "false",
                ["ConnectionStrings:RoomControl"] = "Data Source=unused.db"
            })
            .Build();

        using var first = SingleInstanceLock.Acquire(configuration);
        using var second = SingleInstanceLock.Acquire(configuration);
    }
}
