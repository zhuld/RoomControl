using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

/// <summary>验证新库走迁移、旧版 EnsureCreated 数据库走基线且数据不丢失。</summary>
public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task Initialize_FreshDatabaseAppliesInitialMigration()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using var db = new ControlDbContext(options);

            await DatabaseInitializer.InitializeAsync(db, NullLogger.Instance, CancellationToken.None);

            Assert.Equal(db.Database.GetMigrations().Count(), db.Database.GetAppliedMigrations().Count());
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
    public async Task Initialize_LegacyDatabaseIsBaselinedAndKeepsData()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using (var legacy = new ControlDbContext(options))
            {
                // 模拟旧版 EnsureCreated 建库：有业务表但没有迁移历史，且尚未包含后续新增的表。
                await legacy.Database.EnsureCreatedAsync();
                legacy.Buildings.Add(new Building { Name = "A 栋", Floors = [new Floor { Name = "1F" }] });
                legacy.Rooms.Add(new Room { Name = "A101", Building = "A 栋", Floor = "1F" });
                await legacy.SaveChangesAsync();
                await legacy.Database.ExecuteSqlRawAsync("DROP TABLE \"LoginAttempts\";");
                // 模拟加入乐观并发前的旧库，让后续迁移负责补齐 Version 列。
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"Rooms\" DROP COLUMN \"Version\";");
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"JoinMappings\" DROP COLUMN \"Version\";");
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"ManualTasks\" DROP COLUMN \"Version\";");
                // 模拟新界面偏好迁移前的旧用户表。
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"Users\" DROP COLUMN \"UiPreferencesJson\";");
                // 模拟 analog 列已由早期启动补齐、但 migration history 尚未提交的中断升级。
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"JoinSnapshots\" DROP COLUMN \"SerialValue\";");
            }

            await using (var db = new ControlDbContext(options))
            {
                await DatabaseInitializer.InitializeAsync(db, NullLogger.Instance, CancellationToken.None);

                Assert.Equal(db.Database.GetMigrations().Count(), db.Database.GetAppliedMigrations().Count());
                Assert.Equal("A101", (await db.Rooms.SingleAsync()).Name);
            }

            // 第二次启动不应重复登记迁移或破坏数据。
            await using (var db = new ControlDbContext(options))
            {
                await DatabaseInitializer.InitializeAsync(db, NullLogger.Instance, CancellationToken.None);

                Assert.Equal(db.Database.GetMigrations().Count(), db.Database.GetAppliedMigrations().Count());
                Assert.Equal(1, await db.Rooms.CountAsync());
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static string CreateTempPath() =>
        Path.Combine(Path.GetTempPath(), $"roomcontrol-migration-{Guid.NewGuid():N}.db");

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
