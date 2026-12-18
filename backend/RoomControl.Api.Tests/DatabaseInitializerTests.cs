using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

/// <summary>验证首次启动直接创建完整数据库结构且可正常读写。</summary>
public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task Initialize_FreshDatabaseCreatesSchema()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using var db = new ControlDbContext(options);

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);

            db.Rooms.Add(new Room { Name = "A101", Building = "A 栋", Floor = "1F" });
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.Rooms.CountAsync());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Initialize_MigratesLegacyCameraConfigurationToRtsp()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using (var db = new ControlDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Rooms.Add(new Room
                {
                    Name = "A101",
                    CameraHost = "192.168.1.64",
                    CameraChannel = 2,
                    CameraStream = 1
                });
                await db.SaveChangesAsync();
            }

            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    ALTER TABLE "Rooms" DROP COLUMN "CameraRtspUrl";
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await using (var db = new ControlDbContext(options))
            {
                await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);
                var room = await db.Rooms.SingleAsync();
                Assert.Equal("rtsp://192.168.1.64:554/Streaming/Channels/201", room.CameraRtspUrl);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static string CreateTempPath() =>
        Path.Combine(Path.GetTempPath(), $"roomcontrol-init-{Guid.NewGuid():N}.db");

    private static DbContextOptions<ControlDbContext> CreateOptions(string path) =>
        new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;

    private static void Cleanup(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }
}
