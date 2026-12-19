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

            Assert.False(await DatabaseInitializer.NeedsMigrationBackupAsync(db, CancellationToken.None));
            await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);

            Assert.Equal(
                db.Database.GetMigrations().ToArray(),
                (await db.Database.GetAppliedMigrationsAsync()).ToArray());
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
                Assert.True(await DatabaseInitializer.NeedsMigrationBackupAsync(db, CancellationToken.None));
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

    [Fact]
    public async Task Initialize_AdoptsLegacyDatabaseWithPreviousMigrationHistory()
    {
        var path = CreateTempPath();
        try
        {
            var options = CreateOptions(path);
            await using (var db = new ControlDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Rooms.Add(new Room { Name = "A101", Building = "A 栋", Floor = "1F" });
                await db.SaveChangesAsync();
            }

            const string previousMigration = "20261210235452_InitialCreate";
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    ALTER TABLE "Rooms" ADD COLUMN "CameraSupportsPtz" INTEGER NOT NULL DEFAULT 0;
                    CREATE TABLE "__EFMigrationsHistory" (
                        "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                        "ProductVersion" TEXT NOT NULL
                    );
                    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                    VALUES ($migration, '10.0.15');
                    """;
                command.Parameters.AddWithValue("$migration", previousMigration);
                await command.ExecuteNonQueryAsync();
            }

            await using (var db = new ControlDbContext(options))
            {
                await DatabaseInitializer.InitializeAsync(db, CancellationToken.None);

                var appliedMigrations = await db.Database.GetAppliedMigrationsAsync();
                Assert.Contains(previousMigration, appliedMigrations);
                Assert.All(
                    db.Database.GetMigrations(),
                    migration => Assert.Contains(migration, appliedMigrations));
                var room = await db.Rooms.SingleAsync();
                Assert.Equal("A101", room.Name);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Initialize_RejectsIncompleteUnversionedDatabase()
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

            Assert.Contains("结构不完整", exception.Message);
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Initialize_RejectsUnrecognizedMissingColumn()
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
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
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
