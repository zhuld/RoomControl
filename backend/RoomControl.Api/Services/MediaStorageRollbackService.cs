using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>将独立媒体数据库中的当前录像元数据回滚到核心数据库，并清空媒体库，供应用退回进程内媒体存储模式。</summary>
public sealed class MediaStorageRollbackService(
    IDbContextFactory<ControlDbContext> controlContextFactory,
    IDbContextFactory<MediaDbContext> mediaContextFactory,
    ILogger<MediaStorageRollbackService> logger)
{
    /// <summary>与迁移器一致的迁移标记 ID，用于判断是否执行过迁移。</summary>
    private const string MigrationId = "core-recordings-to-media-v1";

    /// <summary>执行媒体存储回滚：把媒体库最新数据复制回核心库，校验后清空媒体库。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>回滚完成的任务。</returns>
    /// <remarks>
    /// 未执行过迁移时抛出 <see cref="InvalidOperationException"/>；录像关联的教室已不存在时拒绝回滚且不修改核心库。
    /// 核心库覆写与行数校验在同一事务内完成，不一致会回滚核心库事务；核心库提交成功后才在独立事务中清空媒体库
    /// 业务表与迁移标记，确保任何时刻至少保留一份可用数据。回滚成功会以警告级别记录日志。
    /// </remarks>
    public async Task RollbackAsync(CancellationToken cancellationToken)
    {
        await using var control = await controlContextFactory.CreateDbContextAsync(cancellationToken);
        await using var media = await mediaContextFactory.CreateDbContextAsync(cancellationToken);
        // 只有执行过迁移的媒体库才需要回滚；未迁移说明核心库仍是权威数据。
        if (!await media.Migrations.AnyAsync(item => item.Id == MigrationId, cancellationToken))
            throw new InvalidOperationException("尚未执行媒体存储迁移，无需回滚。");

        // 以媒体库当前数据为准加载录像、分段与回收站条目。
        var recordings = await media.CameraRecordings
            .Include(recording => recording.Segments)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var trashedSegments = await media.TrashedRecordingSegments
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        // 回滚前确认所有录像所属教室仍存在，否则恢复后会成为无主录像，直接拒绝且不修改核心库。
        var roomIds = recordings.Select(recording => recording.RoomId).Distinct().ToArray();
        var existingRoomIds = await control.Rooms.AsNoTracking()
            .Where(room => roomIds.Contains(room.Id))
            .Select(room => room.Id)
            .ToHashSetAsync(cancellationToken);
        if (existingRoomIds.Count != roomIds.Length)
            throw new InvalidOperationException(
                "回滚前发现录像关联的教室已不存在；为避免丢失录像元数据，未修改核心数据库。");

        // 覆写核心库旧表并恢复站点保留期设置，数量校验通过后再提交。
        await using var transaction = await control.Database.BeginTransactionAsync(cancellationToken);
        await control.CameraRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        await control.CameraRecordings.ExecuteDeleteAsync(cancellationToken);
        await control.TrashedRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        // 清空旧核心表后按媒体库当前数据重新插入，保持原主键与分段关联。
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
        // 提交核心库之前校验恢复行数，避免部分写入提交后才发现数据缺失。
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

        // 核心库提交成功后才在独立事务中清空媒体库业务表与迁移标记，确保任何时刻至少有一份可用数据。
        await using var mediaTransaction = await media.Database.BeginTransactionAsync(cancellationToken);
        await media.CameraRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        await media.CameraRecordings.ExecuteDeleteAsync(cancellationToken);
        await media.TrashedRecordingSegments.ExecuteDeleteAsync(cancellationToken);
        await media.MediaSettings.ExecuteDeleteAsync(cancellationToken);
        await media.Migrations.ExecuteDeleteAsync(cancellationToken);
        await mediaTransaction.CommitAsync(cancellationToken);

        // 警告级别提醒运维：当前数据已回到核心库且媒体库已清空，属于有副作用的回滚操作。
        logger.LogWarning(
            "Copied current media data back to the legacy database and cleared the media store for application rollback. Recordings: {Recordings}, Segments: {Segments}, TrashedSegments: {TrashedSegments}.",
            restoredRecordings,
            restoredSegments,
            restoredTrash);
    }
}
