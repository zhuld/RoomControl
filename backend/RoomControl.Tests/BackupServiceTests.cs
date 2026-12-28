using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证一致性备份内容与保留份数清理。</summary>
public sealed class BackupServiceTests
{
    [Fact]
    public async Task CreateAsync_BacksUpDedicatedMediaDatabase()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"roomcontrol-media-backup-{Guid.NewGuid():N}");
        var controlPath = Path.Combine(root, "roomcontrol.db");
        var mediaPath = Path.Combine(root, "roomcontrol.media.db");
        var backupDirectory = Path.Combine(root, "backups");
        Directory.CreateDirectory(root);
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:RoomControl"] = $"Data Source={controlPath}",
                    ["ConnectionStrings:Media"] = $"Data Source={mediaPath}",
                    ["Backup:Directory"] = backupDirectory
                })
                .Build();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite($"Data Source={controlPath}"));
            services.AddDbContextFactory<MediaDbContext>(options => options.UseSqlite($"Data Source={mediaPath}"));
            await using var provider = services.BuildServiceProvider();
            var controlFactory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            var mediaFactory = provider.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            await using (var control = await controlFactory.CreateDbContextAsync())
                await control.Database.EnsureCreatedAsync();
            await using (var media = await mediaFactory.CreateDbContextAsync())
            {
                await media.Database.EnsureCreatedAsync();
                media.Migrations.Add(new MediaStorageMigration { Id = "core-recordings-to-media-v1" });
                media.MediaSettings.Add(new MediaSettings { RecordingTrashRetentionDays = 20 });
                await media.SaveChangesAsync();
            }

            var backup = new BackupService(
                controlFactory,
                configuration,
                TimeProvider.System,
                NullLogger<BackupService>.Instance,
                mediaFactory);
            var coreBackup = await backup.CreateAsync(CancellationToken.None);
            var mediaBackup = Assert.Single(backup.List(), item => item.FileName.StartsWith("roomcontrol-media-"));
            Assert.Contains(backup.List(), item => item.FileName == coreBackup.FileName);

            await using var snapshot = new SqliteConnection($"Data Source={Path.Combine(backupDirectory, mediaBackup.FileName)}");
            await snapshot.OpenAsync();
            await using var command = snapshot.CreateCommand();
            command.CommandText = "SELECT RecordingTrashRetentionDays FROM MediaSettings";
            Assert.Equal(20L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>创建Async_Writes Consistent Snapshot And Prunes Old Files。</summary>
    [Fact]
    public async Task CreateAsync_WritesConsistentSnapshotAndPrunesOldFiles()
    {
        // root：目录或查找范围的根路径。
        var root = Path.Combine(AppContext.BaseDirectory, $"roomcontrol-backup-{Guid.NewGuid():N}");
        // databasePath：database Path文件或目录路径。
        var databasePath = Path.Combine(root, "roomcontrol.db");
        // backupDirectory：保存backup Directory值。
        var backupDirectory = Path.Combine(root, "backups");
        Directory.CreateDirectory(root);

        try
        {
            // configuration：保存configuration值。
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:RoomControl"] = $"Data Source={databasePath}",
                    ["Backup:Directory"] = backupDirectory,
                    ["Backup:RetentionCount"] = "2"
                })
                .Build();

            // services：保存services值。
            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
            // provider：保存provider值。
            await using var provider = services.BuildServiceProvider();
            // factory：保存factory值。
            var factory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                db.Rooms.Add(new Room { Name = "A101", Building = "A 栋", Floor = "1F" });
                await db.SaveChangesAsync();
            }

            // time：保存time值。
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero));
            // backup：新创建的 迁移或轮转前创建的备份。
            var backup = new BackupService(
                factory,
                configuration,
                time,
                NullLogger<BackupService>.Instance);

            // first：保存first值。
            var first = await backup.CreateAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(1));
            // second：保存second值。
            var second = await backup.CreateAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(1));
            // third：保存third值。
            var third = await backup.CreateAsync(CancellationToken.None);

            // files：保存files值。
            var files = backup.List();
            Assert.Equal(2, files.Count);
            Assert.DoesNotContain(files, item => item.FileName == first.FileName);
            Assert.Contains(files, item => item.FileName == second.FileName);
            Assert.Contains(files, item => item.FileName == third.FileName);

            // 打开备份文件，确认包含备份时刻的数据。
            await using var snapshot = new SqliteConnection(
                $"Data Source={Path.Combine(backupDirectory, third.FileName)}");
            await snapshot.OpenAsync();
            // command：待执行的命令或数据库命令。
            await using var command = snapshot.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Rooms";
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>表示Fake Time Provider相关的数据和职责。</summary>
    /// <summary>执行Fake Time Provider的具体处理。</summary>
    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        /// <summary>保存所属实例的now状态。</summary>
        private DateTimeOffset _now = now;

        /// <summary>获取Utc Now。</summary>
        public override DateTimeOffset GetUtcNow() => _now;

        /// <summary>执行Advance的具体处理。</summary>
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
