using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using System.Text;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

public readonly record struct RecordingAccess(Guid UserId, bool IsAdmin);

public sealed class CameraRecordingService(
    IDbContextFactory<ControlDbContext> dbFactory,
    MediaMtxClient mediaMtx,
    ICameraSecretProtector secretProtector,
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<CameraRecordingService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<CameraRecordingListItemResponse>> ListAsync(
        string? building,
        string? floor,
        Guid? roomId,
        DateTimeOffset? startUtc,
        DateTimeOffset? endUtc,
        RecordingAccess access,
        CancellationToken cancellationToken)
    {
        if (startUtc.HasValue && endUtc.HasValue && startUtc >= endUtc)
            throw new ArgumentException("录像查询的开始时间必须早于结束时间。");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.CameraRecordings.AsNoTracking()
            .Include(item => item.Room)
            .Include(item => item.Segments)
            .AsQueryable();
        if (!string.IsNullOrEmpty(building))
        {
            query = query.Where(item => item.Room != null &&
                (item.Room.Building.Trim() == building ||
                 (building == "未分配楼栋" && item.Room.Building.Trim() == "")));
        }
        if (!string.IsNullOrEmpty(floor))
        {
            query = query.Where(item => item.Room != null &&
                (item.Room.Floor.Trim() == floor ||
                 (floor == "未分配楼层" && item.Room.Floor.Trim() == "")));
        }
        if (roomId.HasValue)
            query = query.Where(item => item.RoomId == roomId.Value);
        if (startUtc.HasValue)
            query = query.Where(item => item.StartedAtUtc >= startUtc.Value);
        if (endUtc.HasValue)
            query = query.Where(item => item.StartedAtUtc < endUtc.Value);

        var recordings = await query.OrderByDescending(item => item.StartedAtUtc).ToListAsync(cancellationToken);
        return recordings.Select(item => new CameraRecordingListItemResponse(
            item.RoomId,
            item.Room!.Name,
            item.Room.Building,
            item.Room.Floor,
            item.Status != CameraRecordingStatus.Recording && (access.IsAdmin || item.OwnerUserId == access.UserId),
            ToResponse(item))).ToArray();
    }

    public async Task<CameraRecordingStatusResponse> GetStatusAsync(
        Guid roomId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var active = await db.CameraRecordings.AsNoTracking()
            .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
            .OrderByDescending(item => item.StartedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        var items = await db.CameraRecordings.AsNoTracking()
            .Include(item => item.Segments)
            .Where(item => item.RoomId == roomId)
            .OrderByDescending(item => item.StartedAtUtc)
            .ToListAsync(cancellationToken);
        return new CameraRecordingStatusResponse(
            active is not null,
            active?.Id,
            active?.StartedAtUtc,
            items.Select(ToResponse).ToArray());
    }

    public async Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId,
        string actor,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            if (await db.CameraRecordings.AnyAsync(
                    item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording,
                    cancellationToken))
                throw new ConflictException("该教室正在录像，请先停止录制。");

            var sessionId = Guid.NewGuid();
            var directoryName = $"{roomId:N}/{sessionId:N}";
            var root = RecordingRootDirectory();
            var sessionDirectory = GetSessionDirectory(root, directoryName);
            var recordPath = BuildRecordPath(sessionDirectory, room);
            Directory.CreateDirectory(sessionDirectory);
            var rtspUrl = room.CameraRtspUrl.Length > 0
                ? room.CameraRtspUrl
                : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream);
            try
            {
                await mediaMtx.SetRecordingAsync(
                    roomId,
                    rtspUrl,
                    room.CameraUsername,
                    secretProtector.Unprotect(room.CameraPassword),
                    recordPath,
                    true,
                    cancellationToken);
            }
            catch
            {
                Directory.Delete(sessionDirectory, true);
                throw;
            }

            var recording = new CameraRecording
            {
                RoomId = roomId,
                Actor = actor,
                OwnerUserId = ownerUserId,
                DirectoryName = directoryName,
                StorageRoot = root,
                Status = CameraRecordingStatus.Recording,
                StartedAtUtc = DateTimeOffset.UtcNow
            };
            db.CameraRecordings.Add(recording);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Camera recording started. RoomId: {RoomId}, RecordingId: {RecordingId}, StartedAtUtc: {StartedAtUtc}.",
                roomId, recording.Id, recording.StartedAtUtc);
            return await GetStatusAsync(roomId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CameraRecordingStatusResponse> StopAsync(
        Guid roomId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (!await db.Rooms.AnyAsync(item => item.Id == roomId, cancellationToken))
                throw new KeyNotFoundException("教室不存在，可能已被删除。");
            var recording = await db.CameraRecordings
                .AsNoTracking()
                .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
                .OrderByDescending(item => item.StartedAtUtc)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException("该教室当前没有正在进行的录像。");
            var sessionDirectory = GetSessionDirectory(recording);
            var active = await mediaMtx.IsRecordingAsync(roomId, sessionDirectory, cancellationToken);
            if (active)
                active = await mediaMtx.StopRecordingAsync(roomId, cancellationToken);
            if (!active)
                logger.LogWarning(
                    "Camera recording configuration is missing or no longer matches the session when stopping. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                    roomId, recording.Id);
            if (active)
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
            await FinishAsync(db, recording, sessionDirectory,
                active ? CameraRecordingStatus.Completed : CameraRecordingStatus.Failed, cancellationToken);
            return await GetStatusAsync(roomId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var recordings = await db.CameraRecordings.AsNoTracking()
                .Where(item => item.Status == CameraRecordingStatus.Recording)
                .ToListAsync(cancellationToken);
            var interrupted = 0;
            foreach (var recording in recordings)
            {
                var sessionDirectory = GetSessionDirectory(recording);
                if (await mediaMtx.IsRecordingAsync(recording.RoomId, sessionDirectory, cancellationToken))
                    continue;
                logger.LogWarning(
                    "Camera recording configuration is missing or no longer matches the session during reconciliation. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                    recording.RoomId, recording.Id);
                await FinishAsync(db, recording, sessionDirectory, CameraRecordingStatus.Failed, cancellationToken);
                interrupted++;
            }
            return interrupted;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FinishAsync(
        ControlDbContext db,
        CameraRecording recording,
        string sessionDirectory,
        CameraRecordingStatus status,
        CancellationToken cancellationToken)
    {
        var size = await ScanSegmentsAsync(db, recording, sessionDirectory, cancellationToken);
        var endedAtUtc = DateTimeOffset.UtcNow;
        var updated = await db.CameraRecordings
            .Where(item => item.Id == recording.Id && item.Status == CameraRecordingStatus.Recording)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.EndedAtUtc, endedAtUtc)
                .SetProperty(item => item.SizeBytes, size),
                cancellationToken);
        if (updated != 1)
            throw new ConflictException("录像状态已被其他操作修改，请刷新后重试。");
        logger.LogInformation(
            "Camera recording finished. RoomId: {RoomId}, RecordingId: {RecordingId}, Status: {Status}, StartedAtUtc: {StartedAtUtc}, EndedAtUtc: {EndedAtUtc}, SizeBytes: {SizeBytes}.",
            recording.RoomId, recording.Id, status, recording.StartedAtUtc, endedAtUtc, size);
    }

    public async Task DeleteAsync(
        Guid roomId,
        Guid recordingId,
        bool onlyIfEmpty,
        Guid deletedByUserId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var recording = await db.CameraRecordings
                .Include(item => item.Segments)
                .SingleOrDefaultAsync(
                    item => item.Id == recordingId && item.RoomId == roomId,
                    cancellationToken)
                ?? throw new KeyNotFoundException("录像不存在，可能已被删除。");
            if (recording.Status == CameraRecordingStatus.Recording)
                throw new ConflictException("正在录像的会话不能删除，请先停止录制。");

            var sessionDirectory = GetSessionDirectory(recording);
            var trashedFiles = await db.TrashedRecordingSegments.AsNoTracking()
                .Where(item => item.RecordingId == recording.Id)
                .Select(item => item.FileName)
                .ToListAsync(cancellationToken);
            if (onlyIfEmpty && (recording.Segments.Count != 0 ||
                (Directory.Exists(sessionDirectory) &&
                 Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories).Any(file =>
                     !trashedFiles.Contains(Path.GetRelativePath(sessionDirectory, file).Replace('\\', '/'),
                         StringComparer.OrdinalIgnoreCase)))))
                throw new ConflictException("录像记录仍包含文件，不能作为空记录删除。");
            if (!onlyIfEmpty)
                await EnsureNoUntrackedFilesAsync(db, recording, cancellationToken);
            var room = await db.Rooms.SingleAsync(item => item.Id == roomId, cancellationToken);
            foreach (var segment in recording.Segments)
                db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room, deletedByUserId));
            db.CameraRecordings.Remove(recording);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteSegmentAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        RecordingAccess access,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var recording = await db.CameraRecordings.Include(item => item.Segments)
                .SingleOrDefaultAsync(item => item.Id == recordingId && item.RoomId == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("录像不存在，可能已被删除。");
            if (!access.IsAdmin && recording.OwnerUserId != access.UserId)
                return false;
            var segment = recording.Segments.SingleOrDefault(item => item.Id == segmentId)
                ?? throw new KeyNotFoundException("录像片段不存在，可能已被删除。");
            if (recording.Status == CameraRecordingStatus.Recording)
                throw new ConflictException("正在录像的会话不能删除片段，请先停止录制。");

            var path = SegmentPath(GetSessionDirectory(recording), segment.FileName)
                ?? throw new InvalidOperationException("录像片段路径无效。");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (recording.Segments.Any(item => item.Id != segment.Id &&
                    string.Equals(SegmentPath(GetSessionDirectory(recording), item.FileName), path, comparison)))
                throw new ConflictException("多个录像片段引用同一文件，无法单独删除。");
            var remainingSize = recording.Segments.Where(item => item.Id != segment.Id).Sum(item => item.SizeBytes);
            var room = await db.Rooms.SingleAsync(item => item.Id == roomId, cancellationToken);
            db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room, access.UserId));
            db.CameraRecordingSegments.Remove(segment);
            recording.SizeBytes = remainingSize;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task TrashRoomsAsync(ControlDbContext db, IEnumerable<Guid> roomIds, CancellationToken cancellationToken)
    {
        var ids = roomIds.ToArray();
        var recordings = await db.CameraRecordings.Include(item => item.Room).Include(item => item.Segments)
            .Where(item => ids.Contains(item.RoomId)).ToListAsync(cancellationToken);
        if (recordings.Any(item => item.Status == CameraRecordingStatus.Recording))
            throw new ConflictException("请先停止正在进行的录像，再删除教室或导入配置。");
        foreach (var recording in recordings)
        {
            await EnsureNoUntrackedFilesAsync(db, recording, cancellationToken);
            foreach (var segment in recording.Segments)
                db.TrashedRecordingSegments.Add(ToTrash(recording, segment, recording.Room!));
        }
        db.CameraRecordings.RemoveRange(recordings);
    }

    private async Task EnsureNoUntrackedFilesAsync(
        ControlDbContext db, CameraRecording recording, CancellationToken cancellationToken)
    {
        var directory = GetSessionDirectory(recording);
        if (!Directory.Exists(directory))
            return;
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = recording.Segments.Select(segment => segment.FileName).ToHashSet(comparison);
        var trashed = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .Select(item => item.FileName).ToListAsync(cancellationToken);
        known.UnionWith(trashed);
        if (Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Any(file => !known.Contains(Path.GetRelativePath(directory, file).Replace('\\', '/'))))
            throw new ConflictException("录像目录中存在未登记的文件，请先检查并处理后再删除。");
    }

    private TrashedRecordingSegment ToTrash(
        CameraRecording recording, CameraRecordingSegment segment, Room room, Guid? deletedByUserId = null) =>
        new()
        {
            Id = segment.Id,
            RoomId = room.Id,
            RoomName = room.Name,
            Building = room.Building,
            Floor = room.Floor,
            RecordingId = recording.Id,
            Actor = recording.Actor,
            OwnerUserId = recording.OwnerUserId,
            DeletedByUserId = deletedByUserId,
            DirectoryName = recording.DirectoryName,
            StorageRoot = recording.StorageRoot ?? LegacyRootDirectory(),
            RecordingStatus = recording.Status,
            RecordingStartedAtUtc = recording.StartedAtUtc,
            RecordingEndedAtUtc = recording.EndedAtUtc,
            FileName = segment.FileName,
            SizeBytes = segment.SizeBytes,
            StartedAtUtc = segment.StartedAtUtc,
            EndedAtUtc = segment.EndedAtUtc,
            DeletedAtUtc = DateTimeOffset.UtcNow
        };

    public async Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
        return settings?.RecordingTrashRetentionDays ?? SiteSettings.DefaultRecordingTrashRetentionDays;
    }

    public async Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken)
    {
        if (days is < 1 or > 3650)
            throw new ArgumentException("录像回收站保留天数需为 1–3650 天。");
        await RunExclusiveAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var settings = await db.SiteSettings.SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            if (settings is null)
            {
                settings = new SiteSettings();
                db.SiteSettings.Add(settings);
            }
            settings.RecordingTrashRetentionDays = days;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var days = await GetTrashRetentionDaysAsync(cancellationToken);
        var items = await db.TrashedRecordingSegments.AsNoTracking()
            .OrderByDescending(item => item.DeletedAtUtc).ToListAsync(cancellationToken);
        var roomIds = (await db.Rooms.AsNoTracking().Select(item => item.Id).ToListAsync(cancellationToken)).ToHashSet();
        return items.Select(item => new TrashedRecordingSegmentResponse(
            item.Id, item.RoomName, item.Building, item.Floor, item.FileName, item.SizeBytes,
            item.StartedAtUtc, item.DeletedAtUtc, item.DeletedAtUtc.AddDays(days),
            roomIds.Contains(item.RoomId) && (access.IsAdmin || item.DeletedByUserId == access.UserId)))
            .ToArray();
    }

    public async Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken)
    {
        return await RunExclusiveAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var item = await db.TrashedRecordingSegments.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new KeyNotFoundException("回收站录像不存在。");
            if (!access.IsAdmin && item.DeletedByUserId != access.UserId)
                return false;
            if (!await db.Rooms.AnyAsync(room => room.Id == item.RoomId, cancellationToken))
                throw new ConflictException("原教室已删除，无法恢复录像。");
            var sessionDirectory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
            if (ExistingSegmentPath(sessionDirectory, item.FileName) is null)
                throw new KeyNotFoundException("录像文件不存在，无法恢复。");
            var recording = await db.CameraRecordings.Include(recording => recording.Segments)
                .SingleOrDefaultAsync(recording => recording.Id == item.RecordingId, cancellationToken);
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
            else if (recording.RoomId != item.RoomId ||
                     recording.OwnerUserId != item.OwnerUserId ||
                     recording.Status == CameraRecordingStatus.Recording ||
                     !string.Equals(GetSessionDirectory(recording), sessionDirectory,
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

    public async Task<(string Path, string FileName, long Size)> ResolveTrashDownloadAsync(
        Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var item = await db.TrashedRecordingSegments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("回收站录像不存在。");
        var directory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        var path = ExistingSegmentPath(directory, item.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在。");
        return (path, Path.GetFileName(path), new FileInfo(path).Length);
    }

    public async Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken)
    {
        await RunExclusiveAsync(() => DeleteTrashCoreAsync(id, cancellationToken), cancellationToken);
    }

    public async Task ClearTrashAsync(CancellationToken cancellationToken)
    {
        await RunExclusiveAsync(async () =>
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

    private async Task<bool> DeleteTrashCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var item = await db.TrashedRecordingSegments.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("回收站录像不存在。");
        var directory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        var path = SegmentPath(directory, item.FileName)
            ?? throw new InvalidOperationException("回收站录像路径无效。");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var live = await db.CameraRecordingSegments.Include(segment => segment.Recording).AsNoTracking()
            .ToListAsync(cancellationToken);
        var otherTrash = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(segment => segment.Id != id).ToListAsync(cancellationToken);
        var shared = live.Any(segment => segment.Recording is not null && string.Equals(
                SegmentPath(GetSessionDirectory(segment.Recording), segment.FileName), path, comparison)) ||
            otherTrash.Any(segment => string.Equals(
                SegmentPath(GetSessionDirectory(segment.StorageRoot, segment.DirectoryName), segment.FileName), path, comparison));
        if (!shared)
        {
            if (!File.Exists(path))
                logger.LogWarning("Trashed recording segment {SegmentId} is already missing from disk.", id);
            File.Delete(path);
        }
        db.TrashedRecordingSegments.Remove(item);
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogInformation("Permanently deleted trashed recording segment {SegmentId}.", id);
        return true;
    }

    public async Task PurgeExpiredTrashAsync(CancellationToken cancellationToken)
    {
        await RunExclusiveAsync(async () =>
        {
            var days = await GetTrashRetentionDaysAsync(cancellationToken);
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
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

    public async Task<(string Path, string FileName, long Size)> ResolveDownloadAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var segment = await db.CameraRecordingSegments.AsNoTracking()
            .Include(item => item.Recording)
            .SingleOrDefaultAsync(
                item => item.Id == segmentId &&
                        item.RecordingId == recordingId &&
                        item.Recording != null &&
                        item.Recording.RoomId == roomId,
                cancellationToken)
            ?? throw new KeyNotFoundException("录像片段不存在，可能已被删除。");
        var sessionDirectory = GetSessionDirectory(segment.Recording!);
        var fullPath = ExistingSegmentPath(sessionDirectory, segment.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在，可能已被清理。");
        return (fullPath, Path.GetFileName(fullPath), new FileInfo(fullPath).Length);
    }

    private static string? ExistingSegmentPath(string sessionDirectory, string fileName)
    {
        var fullPath = SegmentPath(sessionDirectory, fileName);
        return fullPath is not null && File.Exists(fullPath) ? fullPath : null;
    }

    private static string? SegmentPath(string sessionDirectory, string fileName)
    {
        var fullPath = Path.GetFullPath(Path.Combine(sessionDirectory, fileName));
        var fullSessionDirectory = Path.GetFullPath(sessionDirectory).TrimEnd(Path.DirectorySeparatorChar) +
                                   Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullSessionDirectory, comparison) ? fullPath : null;
    }

    private string LegacyRootDirectory()
    {
        var configured = configuration["Camera:RecordingRoot"];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "data", "recordings")
            : Path.GetFullPath(configured);
    }

    private string RecordingRootDirectory()
    {
        var configured = configuration["RecordingStorage:Root"];
        if (string.IsNullOrWhiteSpace(configured))
            configured = configuration["Camera:RecordingRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());

        var connectionString = configuration.GetConnectionString("RoomControl");
        var dataSource = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : new SqliteConnectionStringBuilder(connectionString).DataSource;
        var directory = string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:"
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        return Path.Combine(directory, "recordings");
    }

    private string GetSessionDirectory(CameraRecording recording) =>
        GetSessionDirectory(recording.StorageRoot ?? LegacyRootDirectory(), recording.DirectoryName);

    private static string GetSessionDirectory(string root, string directoryName)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullSession = Path.GetFullPath(Path.Combine(fullRoot, directoryName));
        var relative = Path.GetRelativePath(fullRoot, fullSession);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative == ".")
            throw new InvalidOperationException("录像目录配置无效。");
        return fullSession;
    }

    internal static string BuildRecordPath(string sessionDirectory, Room room)
    {
        ValidateRecordingPath(sessionDirectory);
        static string SafeName(string value)
        {
            var result = new StringBuilder();
            foreach (var rune in value.EnumerateRunes())
            {
                if (Rune.IsControl(rune) || (rune.IsAscii && "<>:\"/\\|?*%.".Contains((char)rune.Value)))
                    result.Append('_');
                else
                    result.Append(rune.ToString());
            }
            var name = result.ToString().Trim().TrimEnd('.');
            return name.Length == 0 ? "_" : name;
        }

        var prefix = $"{SafeName(room.Building)}_{SafeName(room.Floor)}_{SafeName(room.Name)}";
        if (Encoding.UTF8.GetByteCount(prefix + "_2000-01-01_00-00-00-000000.mp4") > 255)
            throw new ArgumentException("楼栋、楼层和教室名称组合过长，无法创建录像文件。");
        return Path.Combine(sessionDirectory, "%path", $"{prefix}_%Y-%m-%d_%H-%M-%S-%f");
    }

    private static void ValidateRecordingPath(string path)
    {
        if (path.Contains('%'))
            throw new ArgumentException("录像目录不能包含 %，请使用其他路径。");
    }

    private async Task<long> ScanSegmentsAsync(
        ControlDbContext db,
        CameraRecording recording,
        string sessionDirectory,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(sessionDirectory))
        {
            logger.LogWarning(
                "Camera recording directory is missing. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                recording.RoomId, recording.Id);
            return 0;
        }
        var existingSegments = await db.CameraRecordingSegments
            .AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .ToListAsync(cancellationToken);
        var changed = false;
        var totalSize = 0L;
        var scannedSegments = new List<CameraRecordingSegment>();
        foreach (var file in Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories)
                     .Where(file => string.Equals(Path.GetExtension(file), ".mp4", StringComparison.OrdinalIgnoreCase)))
        {
            var relative = Path.GetRelativePath(sessionDirectory, file).Replace('\\', '/');
            var info = new FileInfo(file);
            totalSize += info.Length;
            var existing = existingSegments.FirstOrDefault(item =>
                string.Equals(item.FileName, relative, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.SizeBytes != info.Length)
                {
                    await db.CameraRecordingSegments
                        .Where(item => item.Id == existing.Id)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(item => item.SizeBytes, info.Length),
                            cancellationToken);
                    changed = true;
                }
                existing.SizeBytes = info.Length;
                scannedSegments.Add(existing);
            }
            else
            {
                var start = RecordingSegmentTiming.ReadStart(relative, TimeZoneInfo.Local);
                if (!start.HasValue)
                    logger.LogWarning("无法从录像文件名确定片段开始时间，使用录像会话开始时间：{FileName}", relative);
                var segment = new CameraRecordingSegment
                {
                    RecordingId = recording.Id,
                    FileName = relative,
                    SizeBytes = info.Length,
                    StartedAtUtc = start ?? recording.StartedAtUtc,
                    EndedAtUtc = start.HasValue ? RecordingSegmentTiming.ReadEnd(file, start.Value, logger) : null
                };
                db.CameraRecordingSegments.Add(segment);
                scannedSegments.Add(segment);
                changed = true;
            }
        }
        if (changed)
            await db.SaveChangesAsync(cancellationToken);
        LogSegmentDiagnostics(logger, recording, scannedSegments);
        return totalSize;
    }

    internal static void LogSegmentDiagnostics(
        ILogger logger,
        CameraRecording recording,
        IEnumerable<CameraRecordingSegment> segments)
    {
        var ordered = segments
            .Select(segment => (Segment: segment, Start: RecordingSegmentTiming.ReadStart(segment.FileName, TimeZoneInfo.Local)))
            .OrderBy(item => item.Start)
            .ToArray();
        if (ordered.Length == 0)
            logger.LogWarning("Camera recording has no MP4 segments. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                recording.RoomId, recording.Id);

        CameraRecordingSegment? coveredThrough = null;
        foreach (var (segment, start) in ordered)
        {
            var end = start.HasValue && segment.StartedAtUtc == start.Value ? segment.EndedAtUtc : null;
            logger.LogInformation(
                "Camera recording segment. RoomId: {RoomId}, RecordingId: {RecordingId}, FileName: {FileName}, StartUtc: {StartUtc}, EstimatedEndUtc: {EstimatedEndUtc}, SizeBytes: {SizeBytes}.",
                recording.RoomId, recording.Id, segment.FileName, start, end, segment.SizeBytes);
            if (start.HasValue && coveredThrough?.EndedAtUtc is { } previousEnd &&
                start.Value - previousEnd > TimeSpan.FromSeconds(1))
            {
                logger.LogWarning(
                    "Possible camera recording gap based on file timestamps and MP4 duration. RoomId: {RoomId}, RecordingId: {RecordingId}, PreviousFileName: {PreviousFileName}, NextFileName: {NextFileName}, EstimatedGapStartUtc: {EstimatedGapStartUtc}, NextStartUtc: {NextStartUtc}, GapSeconds: {GapSeconds}.",
                    recording.RoomId, recording.Id, coveredThrough.FileName, segment.FileName, previousEnd, start.Value,
                    (start.Value - previousEnd).TotalSeconds);
            }
            if (!end.HasValue)
                coveredThrough = null;
            else if (coveredThrough?.EndedAtUtc is not { } coveredEnd || end.Value > coveredEnd)
                coveredThrough = segment;
        }
    }

    private CameraRecordingResponse ToResponse(CameraRecording item)
    {
        var segments = item.Segments.Select(segment =>
        {
            var start = segment.StartedAtUtc;
            var end = segment.EndedAtUtc;
            if (start == item.StartedAtUtc)
            {
                if (RecordingSegmentTiming.ReadStart(segment.FileName, TimeZoneInfo.Local) is { } parsedStart)
                {
                    start = parsedStart;
                    end = RecordingSegmentTiming.ReadEnd(
                        ExistingSegmentPath(GetSessionDirectory(item), segment.FileName), start, logger);
                }
                else
                {
                    logger.LogWarning("无法从录像文件名确定片段时间，使用录像会话开始时间：{FileName}", segment.FileName);
                    end = null;
                }
            }
            else if (!end.HasValue)
                end = RecordingSegmentTiming.ReadEnd(
                    ExistingSegmentPath(GetSessionDirectory(item), segment.FileName), start, logger);
            return new CameraRecordingSegmentResponse(segment.Id, segment.FileName, segment.SizeBytes, start, end);
        }).OrderByDescending(segment => segment.StartedAtUtc).ThenBy(segment => segment.Id).ToArray();
        return new(
            item.Id,
            item.Status.ToString(),
            item.Actor,
            item.StartedAtUtc,
            item.EndedAtUtc,
            item.SizeBytes,
            segments);
    }
}
