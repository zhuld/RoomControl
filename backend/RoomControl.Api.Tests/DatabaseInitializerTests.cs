using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

/// <summary>验证数据库初始化创建当前结构并拒绝自动升级已有数据库。</summary>
public sealed class DatabaseInitializerTests
{
    /// <summary>执行初始化_Upgrades Known Schema Only After Backup处理。</summary>
    [Fact]
    public async Task Initialize_UpgradesKnownSchemaOnlyAfterBackup()
    {
        // path：文件或资源的完整路径。
        var path = CreateTempPath();
        // backup：迁移或轮转前创建的备份。
        var backup = path + ".backup";
        try
        {
            // options：方法或连接使用的配置选项。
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
            // db：新创建的 数据库上下文或当前数据库操作句柄。
            await using var db = new ControlDbContext(options);
            await Assert.ThrowsAsync<IOException>(() => DatabaseInitializer.InitializeAsync(
                db, CancellationToken.None, _ => throw new IOException("backup failed")));
            Assert.False(await HasTableAsync(db, "TrashedRecordingSegments"));

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async _ =>
            {
                // source：保存source值。
                await using var source = new SqliteConnection($"Data Source={path}");
                // destination：保存destination值。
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
            // backupDb：保存backup Db值。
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

    /// <summary>执行初始化_Upgrades Recording Ownership After Backup Without Inferring Old Owners处理。</summary>
    [Fact]
    public async Task Initialize_UpgradesRecordingOwnershipAfterBackupWithoutInferringOldOwners()
    {
        // path：文件或资源的完整路径。
        var path = CreateTempPath();
        // backup：迁移或轮转前创建的备份。
        var backup = path + ".backup";
        try
        {
            // options：方法或连接使用的配置选项。
            var options = CreateOptions(path);
            await using (var setup = new ControlDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                // room：新创建的 当前关联的教室。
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

            // db：新创建的 数据库上下文或当前数据库操作句柄。
            await using var db = new ControlDbContext(options);
            await Assert.ThrowsAsync<IOException>(() => DatabaseInitializer.InitializeAsync(
                db, CancellationToken.None, _ => throw new IOException("backup failed")));
            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async _ =>
            {
                // source：保存source值。
                await using var source = new SqliteConnection($"Data Source={path}");
                // destination：保存destination值。
                await using var destination = new SqliteConnection($"Data Source={backup}");
                await source.OpenAsync();
                await destination.OpenAsync();
                source.BackupDatabase(destination);
            });
            Assert.Null((await db.CameraRecordings.SingleAsync()).OwnerUserId);
            // trashed：保存trashed值。
            var trashed = await db.TrashedRecordingSegments.SingleAsync();
            Assert.Null(trashed.OwnerUserId);
            Assert.Null(trashed.DeletedByUserId);
            // backupDb：保存backup Db值。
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

    /// <summary>执行初始化_Fresh Database Creates Schema处理。</summary>
    [Fact]
    public async Task Initialize_FreshDatabaseCreatesSchema()
    {
        // path：文件或资源的完整路径。
        var path = CreateTempPath();
        try
        {
            // options：方法或连接使用的配置选项。
            var options = CreateOptions(path);
            // db：新创建的 数据库上下文或当前数据库操作句柄。
            await using var db = new ControlDbContext(options);

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);

            db.Rooms.Add(new Room { Name = "A101", Building = "A 栋", Floor = "1F" });
            await db.SaveChangesAsync();

            // room：异步操作返回的 当前关联的教室。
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

    /// <summary>执行初始化_Rejects Incomplete Existing Database处理。</summary>
    [Fact]
    public async Task Initialize_RejectsIncompleteExistingDatabase()
    {
        // path：文件或资源的完整路径。
        var path = CreateTempPath();
        try
        {
            // options：方法或连接使用的配置选项。
            var options = CreateOptions(path);
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                // command：待执行的命令或数据库命令。
                await using var command = connection.CreateCommand();
                command.CommandText = """CREATE TABLE "Rooms" ("Id" TEXT PRIMARY KEY);""";
                await command.ExecuteNonQueryAsync();
            }

            // db：新创建的 数据库上下文或当前数据库操作句柄。
            await using var db = new ControlDbContext(options);
            // exception：捕获并用于诊断的异常对象。
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DatabaseInitializer.InitializeAsync(db, CancellationToken.None));

            Assert.Contains("结构与当前版本不一致", exception.Message);
        }
        finally
        {
            Cleanup(path);
        }
    }

    /// <summary>执行初始化_Rejects Existing Database Missing Column处理。</summary>
    [Fact]
    public async Task Initialize_RejectsExistingDatabaseMissingColumn()
    {
        // path：文件或资源的完整路径。
        var path = CreateTempPath();
        try
        {
            // options：方法或连接使用的配置选项。
            var options = CreateOptions(path);
            await using (var setupDb = new ControlDbContext(options))
            {
                await setupDb.Database.EnsureCreatedAsync();
            }

            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                // command：待执行的命令或数据库命令。
                await using var command = connection.CreateCommand();
                command.CommandText = """ALTER TABLE "Users" DROP COLUMN "UiPreferencesJson";""";
                await command.ExecuteNonQueryAsync();
            }

            // db：新创建的 数据库上下文或当前数据库操作句柄。
            await using var db = new ControlDbContext(options);
            // exception：捕获并用于诊断的异常对象。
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

    /// <summary>执行初始化_Assigns Unique Stamps To Legacy Users And Preserves Existing Stamps处理。</summary>
    [Fact]
    public async Task Initialize_AssignsUniqueStampsToLegacyUsersAndPreservesExistingStamps()
    {
        // path：文件或资源的完整路径。
        var path = CreateTempPath();
        try
        {
            // options：方法或连接使用的配置选项。
            var options = CreateOptions(path);
            // db：新创建的 数据库上下文或当前数据库操作句柄。
            await using var db = new ControlDbContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new User { Username = "legacy-one", SecurityStamp = "" },
                new User { Username = "legacy-two", SecurityStamp = " " },
                new User { Username = "current", SecurityStamp = "existing-stamp" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);
            // stamps：保存stamps值。
            var stamps = await db.Users.AsNoTracking().ToDictionaryAsync(user => user.Username, user => user.SecurityStamp);

            Assert.False(string.IsNullOrWhiteSpace(stamps["legacy-one"]));
            Assert.False(string.IsNullOrWhiteSpace(stamps["legacy-two"]));
            Assert.NotEqual(stamps["legacy-one"], stamps["legacy-two"]);
            Assert.Equal("existing-stamp", stamps["current"]);

            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);
            // repeated：保存repeated值。
            var repeated = await db.Users.AsNoTracking().ToDictionaryAsync(user => user.Username, user => user.SecurityStamp);
            Assert.Equal(stamps["legacy-one"], repeated["legacy-one"]);
            Assert.Equal(stamps["legacy-two"], repeated["legacy-two"]);
        }
        finally
        {
            Cleanup(path);
        }
    }

    /// <summary>创建Temp Path。</summary>
    private static string CreateTempPath() =>
        Path.Combine(Path.GetTempPath(), $"roomcontrol-init-{Guid.NewGuid():N}.db");

    /// <summary>创建Options。</summary>
    private static DbContextOptions<ControlDbContext> CreateOptions(string path) =>
        new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;

    /// <summary>判断是否满足Has Table条件。</summary>
    private static async Task<bool> HasTableAsync(ControlDbContext db, string name) =>
        await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = {0}",
                name)
            .SingleAsync() > 0;

    /// <summary>执行Cleanup的具体处理。</summary>
    private static void Cleanup(string path)
    {
        SqliteConnection.ClearAllPools();
        // file：当前循环迭代出的元素。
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
