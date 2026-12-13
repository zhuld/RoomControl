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
    public async Task CreateAsync_WritesConsistentSnapshotAndPrunesOldFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"roomcontrol-backup-{Guid.NewGuid():N}");
        var databasePath = Path.Combine(root, "roomcontrol.db");
        var backupDirectory = Path.Combine(root, "backups");
        Directory.CreateDirectory(root);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:RoomControl"] = $"Data Source={databasePath}",
                    ["Backup:Directory"] = backupDirectory,
                    ["Backup:RetentionCount"] = "2"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                db.Rooms.Add(new Room { Name = "A101", Building = "A 栋", Floor = "1F" });
                await db.SaveChangesAsync();
            }

            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero));
            var backup = new BackupService(
                factory,
                configuration,
                time,
                NullLogger<BackupService>.Instance);

            var first = await backup.CreateAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(1));
            var second = await backup.CreateAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(1));
            var third = await backup.CreateAsync(CancellationToken.None);

            var files = backup.List();
            Assert.Equal(2, files.Count);
            Assert.DoesNotContain(files, item => item.FileName == first.FileName);
            Assert.Contains(files, item => item.FileName == second.FileName);
            Assert.Contains(files, item => item.FileName == third.FileName);

            // 打开备份文件，确认包含备份时刻的数据。
            await using var snapshot = new SqliteConnection(
                $"Data Source={Path.Combine(backupDirectory, third.FileName)}");
            await snapshot.OpenAsync();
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

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
