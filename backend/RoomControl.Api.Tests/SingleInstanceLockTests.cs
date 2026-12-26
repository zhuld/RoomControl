using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证同一数据库只允许一个进程持有实例锁。</summary>
public sealed class SingleInstanceLockTests
{
    /// <summary>执行Second Acquire For Same Database Fails Until First Is Disposed的具体处理。</summary>
    [Fact]
    public void SecondAcquireForSameDatabaseFailsUntilFirstIsDisposed()
    {
        // directory：本次使用的目录。
        var directory = Path.Combine(Path.GetTempPath(), "roomcontrol-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        // databasePath：database Path文件或目录路径。
        var databasePath = Path.Combine(directory, "roomcontrol.db");
        // configuration：保存configuration值。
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
                // exception：捕获并用于诊断的异常对象。
                var exception = Assert.Throws<InvalidOperationException>(() => SingleInstanceLock.Acquire(configuration));
                Assert.Contains("另一个 RoomControl 实例", exception.Message);
            }

            // reacquired：保存reacquired值。
            using var reacquired = SingleInstanceLock.Acquire(configuration);
            Assert.NotNull(reacquired);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>执行Disabled Single Instance Allows Multiple Acquires的具体处理。</summary>
    [Fact]
    public void DisabledSingleInstanceAllowsMultipleAcquires()
    {
        // configuration：保存configuration值。
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SingleInstance:Enabled"] = "false",
                ["ConnectionStrings:RoomControl"] = "Data Source=unused.db"
            })
            .Build();

        // first：保存first值。
        using var first = SingleInstanceLock.Acquire(configuration);
        // second：保存second值。
        using var second = SingleInstanceLock.Acquire(configuration);
    }
}
