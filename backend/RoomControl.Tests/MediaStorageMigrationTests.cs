using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class MediaStorageMigrationTests
{
    [Fact]
    public async Task MigrationIsIdempotentAndRollbackCopiesCurrentMediaStateBack()
    {
        await using var controlConnection = new SqliteConnection("Data Source=:memory:");
        await using var mediaConnection = new SqliteConnection("Data Source=:memory:");
        await controlConnection.OpenAsync();
        await mediaConnection.OpenAsync();

        var controlOptions = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(controlConnection)
            .Options;
        var mediaOptions = new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite(mediaConnection)
            .Options;
        var controlFactory = new ControlFactory(controlOptions);
        var mediaFactory = new MediaFactory(mediaOptions);

        var room = new Room { Name = "Migration test", Building = "A", Floor = "1F" };
        var recording = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "operator",
            DirectoryName = "recording",
            Status = CameraRecordingStatus.Completed
        };
        var segment = new CameraRecordingSegment
        {
            RecordingId = recording.Id,
            FileName = "segment.mp4",
            SizeBytes = 17
        };
        var trashed = new TrashedRecordingSegment
        {
            Id = Guid.NewGuid(),
            RoomId = room.Id,
            RoomName = room.Name,
            Building = room.Building,
            Floor = room.Floor,
            RecordingId = recording.Id,
            Actor = recording.Actor,
            DirectoryName = recording.DirectoryName,
            FileName = "deleted.mp4",
            StorageRoot = Path.GetTempPath(),
            RecordingStatus = CameraRecordingStatus.Completed,
            RecordingStartedAtUtc = recording.StartedAtUtc,
            StartedAtUtc = DateTimeOffset.UtcNow,
            DeletedAtUtc = DateTimeOffset.UtcNow
        };
        await using (var control = new ControlDbContext(controlOptions))
        {
            await control.Database.EnsureCreatedAsync();
            control.Rooms.Add(room);
            control.CameraRecordings.Add(recording);
            control.CameraRecordingSegments.Add(segment);
            control.TrashedRecordingSegments.Add(trashed);
            control.SiteSettings.Add(new SiteSettings { RecordingTrashRetentionDays = 9 });
            await control.SaveChangesAsync();
        }
        await using (var media = new MediaDbContext(mediaOptions))
            await media.Database.EnsureCreatedAsync();

        var migrator = new MediaStorageMigrator(
            controlFactory,
            mediaFactory,
            NullLogger<MediaStorageMigrator>.Instance);
        await migrator.MigrateIfRequiredAsync(CancellationToken.None);
        await migrator.MigrateIfRequiredAsync(CancellationToken.None);

        await using (var media = new MediaDbContext(mediaOptions))
        {
            Assert.Equal(1, await media.CameraRecordings.CountAsync());
            Assert.Equal(1, await media.CameraRecordingSegments.CountAsync());
            Assert.Equal(1, await media.TrashedRecordingSegments.CountAsync());
            Assert.Equal(9, (await media.MediaSettings.SingleAsync()).RecordingTrashRetentionDays);
            var migrated = await media.Migrations.SingleAsync();
            Assert.Equal(1, migrated.RecordingCount);
            Assert.Equal(1, migrated.SegmentCount);
            Assert.Equal(1, migrated.TrashedSegmentCount);
            await media.CameraRecordings.ExecuteUpdateAsync(setters =>
                setters.SetProperty(item => item.Status, CameraRecordingStatus.Failed));
            await media.MediaSettings.ExecuteUpdateAsync(setters =>
                setters.SetProperty(item => item.RecordingTrashRetentionDays, 12));
        }

        var rollback = new MediaStorageRollbackService(
            controlFactory,
            mediaFactory,
            NullLogger<MediaStorageRollbackService>.Instance);
        await rollback.RollbackAsync(CancellationToken.None);

        await using var restored = new ControlDbContext(controlOptions);
        Assert.Equal(CameraRecordingStatus.Failed,
            (await restored.CameraRecordings.SingleAsync()).Status);
        Assert.Equal(1, await restored.CameraRecordingSegments.CountAsync());
        Assert.Equal(1, await restored.TrashedRecordingSegments.CountAsync());
        Assert.Equal(12,
            (await restored.SiteSettings.SingleAsync()).RecordingTrashRetentionDays);

        await using (var media = new MediaDbContext(mediaOptions))
        {
            Assert.Empty(await media.Migrations.ToListAsync());
            Assert.Empty(await media.CameraRecordings.ToListAsync());
        }
        await migrator.MigrateIfRequiredAsync(CancellationToken.None);
        await using var migratedAgain = new MediaDbContext(mediaOptions);
        Assert.Equal(CameraRecordingStatus.Failed,
            (await migratedAgain.CameraRecordings.SingleAsync()).Status);
        Assert.Equal(12,
            (await migratedAgain.MediaSettings.SingleAsync()).RecordingTrashRetentionDays);
    }

    [Fact]
    public async Task MigratorRejectsUnmarkedMediaData()
    {
        await using var controlConnection = new SqliteConnection("Data Source=:memory:");
        await using var mediaConnection = new SqliteConnection("Data Source=:memory:");
        await controlConnection.OpenAsync();
        await mediaConnection.OpenAsync();
        var controlOptions = new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(controlConnection).Options;
        var mediaOptions = new DbContextOptionsBuilder<MediaDbContext>().UseSqlite(mediaConnection).Options;
        await using (var control = new ControlDbContext(controlOptions))
            await control.Database.EnsureCreatedAsync();
        await using (var media = new MediaDbContext(mediaOptions))
        {
            await media.Database.EnsureCreatedAsync();
            media.CameraRecordings.Add(new CameraRecording
            {
                RoomId = Guid.NewGuid(),
                DirectoryName = "recording"
            });
            await media.SaveChangesAsync();
        }

        var migrator = new MediaStorageMigrator(
            new ControlFactory(controlOptions),
            new MediaFactory(mediaOptions),
            NullLogger<MediaStorageMigrator>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            migrator.MigrateIfRequiredAsync(CancellationToken.None));
    }

    [Fact]
    public void MediaConnectionStringRejectsTheCoreDatabasePath()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"roomcontrol-{Guid.NewGuid():N}.db");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Media"] = $"Data Source={databasePath}"
            })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            MediaStorageConnectionString.Resolve(configuration, $"Data Source={databasePath}"));

        Assert.Contains("必须指向独立", exception.Message);
    }

    [Fact]
    public void MediaConnectionStringRejectsControlPathThatIsTheDerivedMediaDatabase()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"roomcontrol-{Guid.NewGuid():N}", "roomcontrol.media.db");
        var configuration = new ConfigurationBuilder().Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            MediaStorageConnectionString.Resolve(configuration, $"Data Source={databasePath}"));

        Assert.Contains("ConnectionStrings:RoomControl", exception.Message);
    }

    [Fact]
    public async Task RollbackRejectsMissingRoomWithoutModifyingEitherDatabase()
    {
        await using var controlConnection = new SqliteConnection("Data Source=:memory:");
        await using var mediaConnection = new SqliteConnection("Data Source=:memory:");
        await controlConnection.OpenAsync();
        await mediaConnection.OpenAsync();
        var controlOptions = new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(controlConnection).Options;
        var mediaOptions = new DbContextOptionsBuilder<MediaDbContext>().UseSqlite(mediaConnection).Options;
        await using (var control = new ControlDbContext(controlOptions))
            await control.Database.EnsureCreatedAsync();
        await using (var media = new MediaDbContext(mediaOptions))
        {
            await media.Database.EnsureCreatedAsync();
            media.Migrations.Add(new MediaStorageMigration { Id = "core-recordings-to-media-v1" });
            media.CameraRecordings.Add(new CameraRecording
            {
                RoomId = Guid.NewGuid(),
                DirectoryName = "recording"
            });
            await media.SaveChangesAsync();
        }

        var rollback = new MediaStorageRollbackService(
            new ControlFactory(controlOptions),
            new MediaFactory(mediaOptions),
            NullLogger<MediaStorageRollbackService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rollback.RollbackAsync(CancellationToken.None));

        await using var verifyControl = new ControlDbContext(controlOptions);
        Assert.Empty(await verifyControl.CameraRecordings.ToListAsync());
        await using var verifyMedia = new MediaDbContext(mediaOptions);
        Assert.Single(await verifyMedia.CameraRecordings.ToListAsync());
        Assert.Single(await verifyMedia.Migrations.ToListAsync());
    }

    private sealed class ControlFactory(DbContextOptions<ControlDbContext> options)
        : IDbContextFactory<ControlDbContext>
    {
        public ControlDbContext CreateDbContext() => new(options);
        public Task<ControlDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class MediaFactory(DbContextOptions<MediaDbContext> options)
        : IDbContextFactory<MediaDbContext>
    {
        public MediaDbContext CreateDbContext() => new(options);
        public Task<MediaDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
