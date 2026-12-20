using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

/// <summary>验证数据库初始化创建当前结构并拒绝自动升级已有数据库。</summary>
public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task Initialize_UpgradesKnownSchemaOnlyAfterBackup()
    {
        var path = CreateTempPath();
        var backup = path + ".backup";
        try
        {
            var options = CreateOptions(path);
            await using (var setup = new ControlDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.Rooms.Add(new Room { Name = "existing" });
                await setup.SaveChangesAsync();
                await setup.Database.ExecuteSqlRawAsync("""
                    DROP TABLE "TrashedRecordingSegments";
                    ALTER TABLE "SiteSettings" DROP COLUMN "RecordingTrashRetentionDays";
                    ALTER TABLE "CameraRecordings" DROP COLUMN "OwnerUserId";
                    """);
            }
            await using var db = new ControlDbContext(options);
            await Assert.ThrowsAsync<IOException>(() => DatabaseInitializer.InitializeAsync(
                db, CancellationToken.None, _ => throw new IOException("backup failed")));
            Assert.False(await HasTableAsync(db, "TrashedRecordingSegments"));

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async _ =>
            {
                await using var source = new SqliteConnection($"Data Source={path}");
                await using var destination = new SqliteConnection($"Data Source={backup}");
                await source.OpenAsync();
                await destination.OpenAsync();
                source.BackupDatabase(destination);
            });
            Assert.True(await HasTableAsync(db, "TrashedRecordingSegments"));
            Assert.Equal(1, await db.Rooms.CountAsync());
            db.SiteSettings.Add(new SiteSettings());
            await db.SaveChangesAsync();
            Assert.Equal(7, (await db.SiteSettings.SingleAsync()).RecordingTrashRetentionDays);
            await using var backupDb = new ControlDbContext(CreateOptions(backup));
            Assert.False(await HasTableAsync(backupDb, "TrashedRecordingSegments"));
            Assert.Equal(1, await backupDb.Rooms.CountAsync());
        }
        finally
        {
            Cleanup(path);
            Cleanup(backup);
        }
    }

    [Fact]
    public async Task Initialize_UpgradesRecordingOwnershipAfterBackupWithoutInferringOldOwners()
    {
        var path = CreateTempPath();
        var backup = path + ".backup";
        try
        {
            var options = CreateOptions(path);
            await using (var setup = new ControlDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                var room = new Room { Name = "existing" };
                setup.Rooms.Add(room);
                setup.CameraRecordings.Add(new CameraRecording
                {
                    RoomId = room.Id, Actor = "operator", DirectoryName = "recording",
                    OwnerUserId = Guid.NewGuid()
                });
                setup.TrashedRecordingSegments.Add(new TrashedRecordingSegment
                {
                    RoomId = room.Id, RoomName = room.Name, Actor = "operator",
                    OwnerUserId = Guid.NewGuid(), DeletedByUserId = Guid.NewGuid()
                });
                await setup.SaveChangesAsync();
                await setup.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE "CameraRecordings" DROP COLUMN "OwnerUserId";
                    ALTER TABLE "TrashedRecordingSegments" DROP COLUMN "OwnerUserId";
                    ALTER TABLE "TrashedRecordingSegments" DROP COLUMN "DeletedByUserId";
                    """);
            }

            await using var db = new ControlDbContext(options);
            await Assert.ThrowsAsync<IOException>(() => DatabaseInitializer.InitializeAsync(
                db, CancellationToken.None, _ => throw new IOException("backup failed")));
            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async _ =>
            {
                await using var source = new SqliteConnection($"Data Source={path}");
                await using var destination = new SqliteConnection($"Data Source={backup}");
                await source.OpenAsync();
                await destination.OpenAsync();
                source.BackupDatabase(destination);
            });
            Assert.Null((await db.CameraRecordings.SingleAsync()).OwnerUserId);
            var trashed = await db.TrashedRecordingSegments.SingleAsync();
            Assert.Null(trashed.OwnerUserId);
            Assert.Null(trashed.DeletedByUserId);
            await using var backupDb = new ControlDbContext(CreateOptions(backup));
            Assert.Equal(0, await backupDb.Database.SqlQueryRaw<int>(
                """SELECT count(*) AS Value FROM pragma_table_info('CameraRecordings') WHERE name = 'OwnerUserId'""")
                .SingleAsync());
        }
        finally
        {
            Cleanup(path);
            Cleanup(backup);
        }
    }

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

            var room = await db.Rooms.SingleAsync();
            db.SiteSettings.Add(new SiteSettings { RecordingRoot = @"D:\recordings" });
            db.CameraRecordings.Add(new CameraRecording
            {
                RoomId = room.Id,
                Actor = "admin",
                DirectoryName = "recording",
                StorageRoot = @"D:\recordings"
            });
            await db.SaveChangesAsync();

            Assert.Equal(@"D:\recordings", (await db.SiteSettings.SingleAsync()).RecordingRoot);
            Assert.Equal(@"D:\recordings", (await db.CameraRecordings.SingleAsync()).StorageRoot);
            Assert.False(await HasTableAsync(db, "__EFMigrationsHistory"));

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);
            Assert.Equal(1, await db.Rooms.CountAsync());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Initialize_RejectsIncompleteExistingDatabase()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """CREATE TABLE "Rooms" ("Id" TEXT PRIMARY KEY);""";
                await command.ExecuteNonQueryAsync();
            }

            await using var db = new ControlDbContext(options);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DatabaseInitializer.InitializeAsync(db, CancellationToken.None));

            Assert.Contains("结构与当前版本不一致", exception.Message);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Initialize_RejectsExistingDatabaseMissingColumn()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using (var setupDb = new ControlDbContext(options))
            {
                await setupDb.Database.EnsureCreatedAsync();
            }

            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """ALTER TABLE "Users" DROP COLUMN "UiPreferencesJson";""";
                await command.ExecuteNonQueryAsync();
            }

            await using var db = new ControlDbContext(options);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DatabaseInitializer.InitializeAsync(db, CancellationToken.None));

            Assert.Contains("Users.UiPreferencesJson", exception.Message);
            Assert.Contains("不会自动升级", exception.Message);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Initialize_AssignsUniqueStampsToLegacyUsersAndPreservesExistingStamps()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using var db = new ControlDbContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new User { Username = "legacy-one", SecurityStamp = "" },
                new User { Username = "legacy-two", SecurityStamp = " " },
                new User { Username = "current", SecurityStamp = "existing-stamp" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);
            var stamps = await db.Users.AsNoTracking().ToDictionaryAsync(user => user.Username, user => user.SecurityStamp);

            Assert.False(string.IsNullOrWhiteSpace(stamps["legacy-one"]));
            Assert.False(string.IsNullOrWhiteSpace(stamps["legacy-two"]));
            Assert.NotEqual(stamps["legacy-one"], stamps["legacy-two"]);
            Assert.Equal("existing-stamp", stamps["current"]);

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);
            var repeated = await db.Users.AsNoTracking().ToDictionaryAsync(user => user.Username, user => user.SecurityStamp);
            Assert.Equal(stamps["legacy-one"], repeated["legacy-one"]);
            Assert.Equal(stamps["legacy-two"], repeated["legacy-two"]);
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

    private static async Task<bool> HasTableAsync(ControlDbContext db, string name) =>
        await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = {0}",
                name)
            .SingleAsync() > 0;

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
