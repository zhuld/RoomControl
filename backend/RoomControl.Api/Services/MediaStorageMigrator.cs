using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>将旧核心数据库中内嵌的录像元数据一次性迁移到独立媒体数据库，并写入迁移标记。</summary>
public sealed class MediaStorageMigrator(
    IDbContextFactory<ControlDbContext> controlContextFactory,
    IDbContextFactory<MediaDbContext> mediaContextFactory,
    ILogger<MediaStorageMigrator> logger)
{
    /// <summary>本次迁移的固定标记 ID，用于幂等判断和回滚定位。</summary>
    private const string MigrationId = "core-recordings-to-media-v1";

    /// <summary>按需执行核心录像数据到媒体库的迁移。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>迁移完成或无需迁移时完成的任务。</returns>
    /// <remarks>
    /// 若媒体库已有迁移标记则直接返回；若媒体库非空却缺少迁移标记，抛 <see cref="InvalidOperationException"/>
    /// 拒绝自动导入以防覆盖数据。迁移在单个事务内复制录像（含分段）、回收站分段与回收站保留期设置并写入迁移标记，
    /// 提交前校验各表行数与迁移记录一致，不一致则抛异常使事务回滚。成功后旧核心库数据保留为只读，供回滚使用。
    /// </remarks>
    public async Task MigrateIfRequiredAsync(CancellationToken cancellationToken)
    {
        await using var control = await controlContextFactory.CreateDbContextAsync(cancellationToken);
        await using var media = await mediaContextFactory.CreateDbContextAsync(cancellationToken);

        // 迁移标记保证只执行一次，重复启动直接跳过。
        if (await media.Migrations.AnyAsync(item => item.Id == MigrationId, cancellationToken))
            return;

        // 目标库非空却无迁移标记，说明来源不明，拒绝导入以防止覆盖已有媒体数据。
        if (await media.CameraRecordings.AnyAsync(cancellationToken) ||
            await media.CameraRecordingSegments.AnyAsync(cancellationToken) ||
            await media.TrashedRecordingSegments.AnyAsync(cancellationToken) ||
            await media.MediaSettings.AnyAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "媒体数据库包含数据但缺少迁移标记；为避免覆盖数据，拒绝自动导入旧录像。");
        }

        // 从核心库只读加载旧录像（含分段）、回收站分段与站点设置。
        var recordings = await control.CameraRecordings
            .Include(recording => recording.Segments)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var trashedSegments = await control.TrashedRecordingSegments
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var oldSettings = await control.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(settings => settings.Id == SiteSettings.SingletonId, cancellationToken);

        // 复制数据、写迁移标记与数量校验必须在同一事务中完成。
        await using var transaction = await media.Database.BeginTransactionAsync(cancellationToken);
        // 直接复用原实体主键，保持录像与分段关联以及回收站引用不变。
        media.CameraRecordings.AddRange(recordings);
        media.TrashedRecordingSegments.AddRange(trashedSegments);
        if (oldSettings is not null)
        {
            media.MediaSettings.Add(new MediaSettings
            {
                RecordingTrashRetentionDays = oldSettings.RecordingTrashRetentionDays
            });
        }

        // 迁移记录保存本次复制的数量，作为提交前的校验基线。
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

        // 数量不一致说明写入不完整，抛出异常使事务回滚，避免留下半迁移状态。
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
        // 旧表数据不删除，保留回滚能力；日志记录本次迁移规模。
        logger.LogInformation(
            "Migrated media data to the dedicated database. Recordings: {Recordings}, Segments: {Segments}, TrashedSegments: {TrashedSegments}. Legacy rows remain read-only for rollback.",
            migration.RecordingCount,
            migration.SegmentCount,
            migration.TrashedSegmentCount);
    }
}
