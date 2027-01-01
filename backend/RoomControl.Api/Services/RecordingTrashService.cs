using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>管理录像回收站：读取/修改保留天数、列出/恢复/下载/永久删除与过期清理。</summary>
internal sealed class RecordingTrashService(
    IDbContextFactory<MediaDbContext> dbFactory,
    IMediaRoomCatalog roomCatalog,
    MediaOperationCoordinator coordinator,
    RecordingStorageLayout layout,
    ILogger logger)
{
    /// <summary>单次回收站列表最多返回的最新条目数。</summary>
    private const int MaxListedTrashItems = 1000;

    /// <summary>读取回收站片段对应的教室位置与原始文件名，用于审计日志目标解析。</summary>
    /// <param name="id">回收站片段主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>审计信息；片段不存在时返回 null。</returns>
    public async Task<TrashAuditInfo?> GetTrashAuditInfoAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var item = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(segment => segment.Id == id)
            .Select(segment => new
            {
                segment.Building,
                segment.Floor,
                segment.RoomName,
                segment.FileName
            })
            .SingleOrDefaultAsync(cancellationToken);
        return item is null
            ? null
            : new TrashAuditInfo(item.Building, item.Floor, item.RoomName, item.FileName);
    }

    /// <summary>读取录像回收站保留天数，未保存设置时使用默认值。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>保留天数。</returns>
    public async Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.MediaSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == MediaSettings.SingletonId, cancellationToken);
        return settings?.RecordingTrashRetentionDays ?? SiteSettings.DefaultRecordingTrashRetentionDays;
    }

    /// <summary>设置录像回收站保留天数；在媒体操作互斥锁内写入单例设置。</summary>
    /// <param name="days">保留天数，范围 1–3650。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ArgumentException">天数超出允许范围。</exception>
    public async Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken)
    {
        if (days is < 1 or > 3650)
            throw new ArgumentException("录像回收站保留天数需为 1–3650 天。");
        await coordinator.RunExclusiveAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var settings = await db.MediaSettings.SingleOrDefaultAsync(
                item => item.Id == MediaSettings.SingletonId, cancellationToken);
            if (settings is null)
            {
                settings = new MediaSettings();
                db.MediaSettings.Add(settings);
            }
            settings.RecordingTrashRetentionDays = days;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>列出回收站中的录像片段，并计算到期时间与当前用户是否可管理。</summary>
    /// <param name="access">当前用户权限，管理员或删除者本人可管理。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按删除时间倒序排列的回收站条目。</returns>
    public async Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var days = await GetTrashRetentionDaysAsync(cancellationToken);
        // 仅加载最近的一批回收站条目，避免历史积累导致单次响应无限增大。
        var items = await db.TrashedRecordingSegments.AsNoTracking()
            .OrderByDescending(item => item.DeletedAtUtc)
            .Take(MaxListedTrashItems)
            .ToListAsync(cancellationToken);
        // 教室已删除的回收站条目不可恢复，前端据 CanRestore 标志禁用恢复按钮。
        var roomIds = (await roomCatalog.FindManyAsync(
                items.Select(item => item.RoomId), cancellationToken))
            .Select(room => room.Id)
            .ToHashSet();
        return items.Select(item => new TrashedRecordingSegmentResponse(
            item.Id, item.RoomName, item.Building, item.Floor, item.FileName, item.SizeBytes,
            item.StartedAtUtc, item.DeletedAtUtc, item.DeletedAtUtc.AddDays(days),
            roomIds.Contains(item.RoomId) && (access.IsAdmin || item.DeletedByUserId == access.UserId)))
            .ToArray();
    }

    /// <summary>把回收站片段恢复到原录像会话。</summary>
    /// <param name="id">回收站片段主键。</param>
    /// <param name="access">当前用户权限；非管理员且非删除者本人时返回 false。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>恢复成功返回 <c>true</c>；无权限返回 <c>false</c>。</returns>
    /// <exception cref="KeyNotFoundException">回收站条目或磁盘文件不存在。</exception>
    /// <exception cref="ConflictException">原教室已删除，或原会话所属教室/拥有者/目录已变化。</exception>
    /// <remarks>
    /// 原会话记录仍存在时必须与回收站保存的元数据一致才合并回去；
    /// 若会话记录已被删除（例如仅删除了片段后又清理了空会话），则按回收站快照重建会话记录。
    /// </remarks>
    public async Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken)
    {
        return await coordinator.RunExclusiveAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var item = await db.TrashedRecordingSegments.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new KeyNotFoundException("回收站录像不存在。");
            if (!access.IsAdmin && item.DeletedByUserId != access.UserId)
                return false;
            if (await roomCatalog.FindAsync(item.RoomId, cancellationToken) is null)
                throw new ConflictException("原教室已删除，无法恢复录像。");
            var sessionDirectory = RecordingStorageLayout.GetSessionDirectory(item.StorageRoot, item.DirectoryName);
            if (RecordingStorageLayout.ExistingSegmentPath(sessionDirectory, item.FileName) is null)
                throw new KeyNotFoundException("录像文件不存在，无法恢复。");
            var recording = await db.CameraRecordings.Include(recording => recording.Segments)
                .SingleOrDefaultAsync(recording => recording.Id == item.RecordingId, cancellationToken);
            // 会话记录不存在时按回收站中保存的快照重建，保持原会话 ID 与文件目录不变。
            if (recording is null)
            {
                recording = new CameraRecording
                {
                    Id = item.RecordingId, RoomId = item.RoomId, Actor = item.Actor,
                    OwnerUserId = item.OwnerUserId,
                    DirectoryName = item.DirectoryName, StorageRoot = item.StorageRoot,
                    Status = item.RecordingStatus, StartedAtUtc = item.RecordingStartedAtUtc,
                    EndedAtUtc = item.RecordingEndedAtUtc
                };
                db.CameraRecordings.Add(recording);
            }
            // 会话仍存在时必须与回收站快照属于同一教室、拥有者和存储目录，且不能是进行中的会话。
            else if (recording.RoomId != item.RoomId ||
                     recording.OwnerUserId != item.OwnerUserId ||
                     recording.Status == CameraRecordingStatus.Recording ||
                     !string.Equals(layout.GetSessionDirectory(recording), sessionDirectory,
                         OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ConflictException("原录像会话已改变，无法恢复文件。");
            if (recording.Segments.Any(segment => string.Equals(segment.FileName, item.FileName, StringComparison.OrdinalIgnoreCase)))
                throw new ConflictException("原录像会话已包含该文件。");
            db.CameraRecordingSegments.Add(new CameraRecordingSegment
            {
                Id = item.Id, RecordingId = recording.Id, FileName = item.FileName,
                SizeBytes = item.SizeBytes, StartedAtUtc = item.StartedAtUtc, EndedAtUtc = item.EndedAtUtc
            });
            recording.SizeBytes += item.SizeBytes;
            db.TrashedRecordingSegments.Remove(item);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>打开回收站片段供下载，返回只读文件流与展示文件名。</summary>
    /// <param name="id">回收站片段主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>媒体下载句柄。</returns>
    /// <exception cref="KeyNotFoundException">回收站条目或磁盘文件不存在。</exception>
    public async Task<MediaDownload> OpenTrashDownloadAsync(
        Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var item = await db.TrashedRecordingSegments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("回收站录像不存在。");
        var directory = RecordingStorageLayout.GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        var path = RecordingStorageLayout.ExistingSegmentPath(directory, item.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在。");
        return new MediaDownload(RecordingStorageLayout.OpenFile(path), Path.GetFileName(path));
    }

    /// <summary>永久删除回收站中的单个片段（文件与记录），在媒体操作互斥锁内执行。</summary>
    /// <param name="id">回收站片段主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken)
    {
        await coordinator.RunExclusiveAsync(() => DeleteTrashCoreAsync(id, cancellationToken), cancellationToken);
    }

    /// <summary>清空录像回收站：按删除时间从旧到新逐个永久删除。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ClearTrashAsync(CancellationToken cancellationToken)
    {
        await coordinator.RunExclusiveAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var ids = await db.TrashedRecordingSegments.AsNoTracking()
                .OrderBy(item => item.DeletedAtUtc)
                .Select(item => item.Id).ToListAsync(cancellationToken);
            foreach (var id in ids)
                await DeleteTrashCoreAsync(id, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>永久删除一条回收站记录：若没有其他有效或回收站片段引用同一文件，则一并删除磁盘文件。</summary>
    /// <param name="id">回收站片段主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>删除成功返回 <c>true</c>。</returns>
    /// <remarks>调用方必须已持有媒体操作协调器锁（本方法不再加锁，避免不可重入锁死锁）。</remarks>
    private async Task<bool> DeleteTrashCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var item = await db.TrashedRecordingSegments.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("回收站录像不存在。");
        var directory = RecordingStorageLayout.GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        var path = RecordingStorageLayout.SegmentPath(directory, item.FileName)
            ?? throw new InvalidOperationException("回收站录像路径无效。");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // 同一物理文件可能同时被有效片段、其他回收站条目引用，存在任一引用时只删记录不删文件。
        var live = await db.CameraRecordingSegments.Include(segment => segment.Recording).AsNoTracking()
            .ToListAsync(cancellationToken);
        var otherTrash = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(segment => segment.Id != id).ToListAsync(cancellationToken);
        var shared = live.Any(segment => segment.Recording is not null && string.Equals(
                RecordingStorageLayout.SegmentPath(layout.GetSessionDirectory(segment.Recording), segment.FileName),
                path, comparison)) ||
            otherTrash.Any(segment => string.Equals(
                RecordingStorageLayout.SegmentPath(
                    RecordingStorageLayout.GetSessionDirectory(segment.StorageRoot, segment.DirectoryName),
                    segment.FileName),
                path, comparison));
        if (!shared)
        {
            var fileMissing = !File.Exists(path);
            if (fileMissing)
                logger.LogWarning("Trashed recording segment {SegmentId} is already missing from disk.", id);
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
                if (!fileMissing)
                    logger.LogWarning("Trashed recording segment {SegmentId} is already missing from disk.", id);
            }
        }
        db.TrashedRecordingSegments.Remove(item);
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogInformation("Permanently deleted trashed recording segment {SegmentId}.", id);
        return true;
    }

    /// <summary>清理超过回收站保留天数的片段；单个文件删除失败只记日志，留待下次重试。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task PurgeExpiredTrashAsync(CancellationToken cancellationToken)
    {
        await coordinator.RunExclusiveAsync(async () =>
        {
            var days = await GetTrashRetentionDaysAsync(cancellationToken);
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // 删除时间早于截止时刻的回收站条目视为到期。
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
            var ids = await db.TrashedRecordingSegments.AsNoTracking()
                .Where(item => item.DeletedAtUtc <= cutoff).Select(item => item.Id).ToListAsync(cancellationToken);
            foreach (var id in ids)
            {
                try
                {
                    await DeleteTrashCoreAsync(id, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "Failed to purge trashed recording segment {SegmentId}; it will be retried.", id);
                }
            }
            return true;
        }, cancellationToken);
    }
}
