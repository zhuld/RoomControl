using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

public sealed class MediaStorageMigrator(
    IDbContextFactory<ControlDbContext> controlContextFactory,
    IDbContextFactory<MediaDbContext> mediaContextFactory,
    ILogger<MediaStorageMigrator> logger)
{
    private const string MigrationId = "core-recordings-to-media-v1";

    public async Task MigrateIfRequiredAsync(CancellationToken cancellationToken)
    {
        await using var control = await controlContextFactory.CreateDbContextAsync(cancellationToken);
        await using var media = await mediaContextFactory.CreateDbContextAsync(cancellationToken);

        if (await media.Migrations.AnyAsync(item => item.Id == MigrationId, cancellationToken))
            return;

        if (await media.CameraRecordings.AnyAsync(cancellationToken) ||
            await media.CameraRecordingSegments.AnyAsync(cancellationToken) ||
            await media.TrashedRecordingSegments.AnyAsync(cancellationToken) ||
            await media.MediaSettings.AnyAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "媒体数据库包含数据但缺少迁移标记；为避免覆盖数据，拒绝自动导入旧录像。");
        }

        var recordings = await control.CameraRecordings
            .Include(recording => recording.Segments)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var trashedSegments = await control.TrashedRecordingSegments
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var oldSettings = await control.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(settings => settings.Id == SiteSettings.SingletonId, cancellationToken);

        await using var transaction = await media.Database.BeginTransactionAsync(cancellationToken);
        media.CameraRecordings.AddRange(recordings);
        media.TrashedRecordingSegments.AddRange(trashedSegments);
        if (oldSettings is not null)
        {
            media.MediaSettings.Add(new MediaSettings
            {
                RecordingTrashRetentionDays = oldSettings.RecordingTrashRetentionDays
            });
        }

        var migration = new MediaStorageMigration
        {
            Id = MigrationId,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            RecordingCount = recordings.Count,
            SegmentCount = recordings.Sum(recording => recording.Segments.Count),
            TrashedSegmentCount = trashedSegments.Count
        };
        media.Migrations.Add(migration);
        await media.SaveChangesAsync(cancellationToken);

        var persistedRecordings = await media.CameraRecordings.CountAsync(cancellationToken);
        var persistedSegments = await media.CameraRecordingSegments.CountAsync(cancellationToken);
        var persistedTrash = await media.TrashedRecordingSegments.CountAsync(cancellationToken);
        if (persistedRecordings != migration.RecordingCount ||
            persistedSegments != migration.SegmentCount ||
            persistedTrash != migration.TrashedSegmentCount)
        {
            throw new InvalidOperationException(
                "迁移后的录像记录数量与旧数据库不一致；事务已回滚。");
        }

        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation(
            "Migrated media data to the dedicated database. Recordings: {Recordings}, Segments: {Segments}, TrashedSegments: {TrashedSegments}. Legacy rows remain read-only for rollback.",
            migration.RecordingCount,
            migration.SegmentCount,
            migration.TrashedSegmentCount);
    }
}
