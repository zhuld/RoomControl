using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

public sealed class MediaStorageRollbackService(
    IDbContextFactory<ControlDbContext> controlContextFactory,
    IDbContextFactory<MediaDbContext> mediaContextFactory,
    ILogger<MediaStorageRollbackService> logger)
{
    private const string MigrationId = "core-recordings-to-media-v1";

    public async Task RollbackAsync(CancellationToken cancellationToken)
    {
        await using var control = await controlContextFactory.CreateDbContextAsync(cancellationToken);
        await using var media = await mediaContextFactory.CreateDbContextAsync(cancellationToken);
        if (!await media.Migrations.AnyAsync(item => item.Id == MigrationId, cancellationToken))
            throw new InvalidOperationException("尚未执行媒体存储迁移，无需回滚。");

        var recordings = await media.CameraRecordings
            .Include(recording => recording.Segments)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var trashedSegments = await media.TrashedRecordingSegments
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var roomIds = recordings.Select(recording => recording.RoomId).Distinct().ToArray();
        var existingRoomIds = await control.Rooms.AsNoTracking()
            .Where(room => roomIds.Contains(room.Id))
            .Select(room => room.Id)
            .ToHashSetAsync(cancellationToken);
        if (existingRoomIds.Count != roomIds.Length)
            throw new InvalidOperationException(
                "回滚前发现录像关联的教室已不存在；为避免丢失录像元数据，未修改核心数据库。");

        await using var transaction = await control.Database.BeginTransactionAsync(cancellationToken);
        await control.CameraRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        await control.CameraRecordings.ExecuteDeleteAsync(cancellationToken);
        await control.TrashedRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        control.CameraRecordings.AddRange(recordings);
        control.TrashedRecordingSegments.AddRange(trashedSegments);

        var mediaSettings = await media.MediaSettings.AsNoTracking()
            .SingleOrDefaultAsync(settings => settings.Id == MediaSettings.SingletonId, cancellationToken);
        if (mediaSettings is not null)
        {
            var siteSettings = await control.SiteSettings
                .SingleOrDefaultAsync(settings => settings.Id == SiteSettings.SingletonId, cancellationToken);
            if (siteSettings is null)
            {
                siteSettings = new SiteSettings();
                control.SiteSettings.Add(siteSettings);
            }
            siteSettings.RecordingTrashRetentionDays = mediaSettings.RecordingTrashRetentionDays;
        }

        await control.SaveChangesAsync(cancellationToken);
        var restoredRecordings = await control.CameraRecordings.CountAsync(cancellationToken);
        var restoredSegments = await control.CameraRecordingSegments.CountAsync(cancellationToken);
        var restoredTrash = await control.TrashedRecordingSegments.CountAsync(cancellationToken);
        if (restoredRecordings != recordings.Count ||
            restoredSegments != recordings.Sum(recording => recording.Segments.Count) ||
            restoredTrash != trashedSegments.Count)
        {
            throw new InvalidOperationException("回滚后媒体记录数量不一致；核心数据库事务已回滚。");
        }

        await transaction.CommitAsync(cancellationToken);

        await using var mediaTransaction = await media.Database.BeginTransactionAsync(cancellationToken);
        await media.CameraRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        await media.CameraRecordings.ExecuteDeleteAsync(cancellationToken);
        await media.TrashedRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        await media.MediaSettings.ExecuteDeleteAsync(cancellationToken);
        await media.Migrations.ExecuteDeleteAsync(cancellationToken);
        await mediaTransaction.CommitAsync(cancellationToken);

        logger.LogWarning(
            "Copied current media data back to the legacy database and cleared the media store for application rollback. Recordings: {Recordings}, Segments: {Segments}, TrashedSegments: {TrashedSegments}.",
            restoredRecordings,
            restoredSegments,
            restoredTrash);
    }
}
