using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using System.Text;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>携带录像查询或操作所需的用户标识及管理员标志。</summary>
public readonly record struct RecordingAccess(Guid UserId, bool IsAdmin);

/// <summary>提供Camera Recording Service的业务操作与状态协调。</summary>
public sealed class CameraRecordingService(
    IDbContextFactory<MediaDbContext> dbFactory,
    IMediaRoomCatalog roomCatalog,
    MediaMtxClient mediaMtx,
    ICameraSecretProtector secretProtector,
    IConfiguration configuration,
    IHostEnvironment environment,
    RecordingPreviewService previews,
    MediaOperationCoordinator coordinator,
    ILogger<CameraRecordingService> logger) : IMediaService
{
    /// <summary>按筛选条件列出录像列表。</summary>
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

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // query：组合后的查询或筛选条件。
        var query = db.CameraRecordings.AsNoTracking()
            .Include(item => item.Segments)
            .AsQueryable();
        if (roomId.HasValue)
            query = query.Where(item => item.RoomId == roomId.Value);
        if (startUtc.HasValue)
            query = query.Where(item => item.StartedAtUtc >= startUtc.Value);
        if (endUtc.HasValue)
            query = query.Where(item => item.StartedAtUtc < endUtc.Value);

        // recordings：异步操作返回的 本次查询到的录像集合。
        var recordings = await query.OrderByDescending(item => item.StartedAtUtc).ToListAsync(cancellationToken);
        var rooms = (await roomCatalog.FindManyAsync(
                recordings.Select(item => item.RoomId), cancellationToken))
            .ToDictionary(room => room.Id);
        return recordings
            .Where(item => rooms.ContainsKey(item.RoomId))
            .Where(item => string.IsNullOrEmpty(building) ||
                MatchesLocation(rooms[item.RoomId].Building, building, "未分配楼栋"))
            .Where(item => string.IsNullOrEmpty(floor) ||
                MatchesLocation(rooms[item.RoomId].Floor, floor, "未分配楼层"))
            .Select(item =>
            {
                var room = rooms[item.RoomId];
                return new CameraRecordingListItemResponse(
                    item.RoomId,
                    room.Name,
                    room.Building,
                    room.Floor,
                    item.Status != CameraRecordingStatus.Recording &&
                    (access.IsAdmin || item.OwnerUserId == access.UserId),
                    ToResponse(item));
            }).ToArray();
    }

    /// <summary>获取Status。</summary>
    public async Task<CameraRecordingStatusResponse> GetStatusAsync(
        Guid roomId,
        CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // active：保存active值。
        var active = await db.CameraRecordings.AsNoTracking()
            .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
            .OrderByDescending(item => item.StartedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        // items：异步操作返回的 本次读取或待处理的集合。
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

    public async Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.CameraRecordings.AsNoTracking()
            .Where(recording => recording.Status == CameraRecordingStatus.Recording)
            .Select(recording => recording.RoomId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
    }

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

    /// <summary>执行启动Start处理。</summary>
    public async Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId,
        string actor,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // room：异步操作返回的 当前关联的教室。
            var room = await roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            if (await db.CameraRecordings.AnyAsync(
                    item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording,
                    cancellationToken))
                throw new ConflictException("该教室正在录像，请先停止录制。");

            // sessionId：session Id唯一标识。
            var sessionId = Guid.NewGuid();
            // directoryName：目录名称或相对目录路径。
            var directoryName = $"{roomId:N}/{sessionId:N}";
            // root：目录或查找范围的根路径。
            var root = RecordingRootDirectory();
            // sessionDirectory：保存session Directory值。
            var sessionDirectory = GetSessionDirectory(root, directoryName);
            // recordPath：record Path文件或目录路径。
            var recordPath = BuildRecordPath(sessionDirectory, room);
            Directory.CreateDirectory(sessionDirectory);
            // rtspUrl：rtsp Url资源地址。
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

            // recording：新创建的 当前录像对象。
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
            coordinator.Release();
        }
    }

    /// <summary>执行停止Stop处理。</summary>
    public async Task<CameraRecordingStatusResponse> StopAsync(
        Guid roomId,
        CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (await roomCatalog.FindAsync(roomId, cancellationToken) is null)
                throw new KeyNotFoundException("教室不存在，可能已被删除。");
            // recording：异步操作返回的 当前录像对象。
            var recording = await db.CameraRecordings
                .AsNoTracking()
                .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
                .OrderByDescending(item => item.StartedAtUtc)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException("该教室当前没有正在进行的录像。");
            // sessionDirectory：保存session Directory值。
            var sessionDirectory = GetSessionDirectory(recording);
            // active：保存active值。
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
            coordinator.Release();
        }
    }

    /// <summary>执行Reconcile的具体处理。</summary>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // recordings：异步操作返回的 本次查询到的录像集合。
            var recordings = await db.CameraRecordings.AsNoTracking()
                .Where(item => item.Status == CameraRecordingStatus.Recording)
                .ToListAsync(cancellationToken);
            // interrupted：保存interrupted值。
            var interrupted = 0;
            // recording：当前循环迭代出的元素。
            foreach (var recording in recordings)
            {
                // sessionDirectory：保存session Directory值。
                var sessionDirectory = GetSessionDirectory(recording);
                if (await mediaMtx.IsRecordingAsync(recording.RoomId, sessionDirectory, cancellationToken))
                    continue;
                logger.LogWarning(
                    "Camera recording configuration is missing or no longer matches the session during reconciliation. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                    recording.RoomId, recording.Id);
                await FinishAsync(db, recording, sessionDirectory, CameraRecordingStatus.Failed, cancellationToken);
                interrupted++;
            }
            // interrupted：保存interrupted值。
            return interrupted;
        }
        finally
        {
            coordinator.Release();
        }
    }

    /// <summary>执行Finish的具体处理。</summary>
    private async Task FinishAsync(
        MediaDbContext db,
        CameraRecording recording,
        string sessionDirectory,
        CameraRecordingStatus status,
        CancellationToken cancellationToken)
    {
        // size：保存size值。
        var size = await ScanSegmentsAsync(db, recording, sessionDirectory, cancellationToken);
        // endedAtUtc：ended At Utc UTC 时间。
        var endedAtUtc = DateTimeOffset.UtcNow;
        // updated：保存updated值。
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

    /// <summary>执行删除Delete处理。</summary>
    public async Task DeleteAsync(
        Guid roomId,
        Guid recordingId,
        bool onlyIfEmpty,
        Guid deletedByUserId,
        CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // recording：异步操作返回的 当前录像对象。
            var recording = await db.CameraRecordings
                .Include(item => item.Segments)
                .SingleOrDefaultAsync(
                    item => item.Id == recordingId && item.RoomId == roomId,
                    cancellationToken)
                ?? throw new KeyNotFoundException("录像不存在，可能已被删除。");
            if (recording.Status == CameraRecordingStatus.Recording)
                throw new ConflictException("正在录像的会话不能删除，请先停止录制。");

            // sessionDirectory：保存session Directory值。
            var sessionDirectory = GetSessionDirectory(recording);
            // trashedFiles：保存trashed Files值。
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
            // room：异步操作返回的 当前关联的教室。
            var room = await roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            // segment：当前循环迭代出的元素。
            foreach (var segment in recording.Segments)
                db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room, deletedByUserId));
            db.CameraRecordings.Remove(recording);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            coordinator.Release();
        }
    }

    /// <summary>执行删除Segment处理。</summary>
    public async Task<bool> DeleteSegmentAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        RecordingAccess access,
        CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // recording：异步操作返回的 当前录像对象。
            var recording = await db.CameraRecordings.Include(item => item.Segments)
                .SingleOrDefaultAsync(item => item.Id == recordingId && item.RoomId == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("录像不存在，可能已被删除。");
            if (!access.IsAdmin && recording.OwnerUserId != access.UserId)
                return false;
            // segment：录像或时间段中的一个片段。
            var segment = recording.Segments.SingleOrDefault(item => item.Id == segmentId)
                ?? throw new KeyNotFoundException("录像片段不存在，可能已被删除。");
            if (recording.Status == CameraRecordingStatus.Recording)
                throw new ConflictException("正在录像的会话不能删除片段，请先停止录制。");

            // path：文件或资源的完整路径。
            var path = SegmentPath(GetSessionDirectory(recording), segment.FileName)
                ?? throw new InvalidOperationException("录像片段路径无效。");
            // comparison：保存comparison值。
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (recording.Segments.Any(item => item.Id != segment.Id &&
                    string.Equals(SegmentPath(GetSessionDirectory(recording), item.FileName), path, comparison)))
                throw new ConflictException("多个录像片段引用同一文件，无法单独删除。");
            // remainingSize：保存remaining Size值。
            var remainingSize = recording.Segments.Where(item => item.Id != segment.Id).Sum(item => item.SizeBytes);
            // room：异步操作返回的 当前关联的教室。
            var room = await roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room, access.UserId));
            db.CameraRecordingSegments.Remove(segment);
            recording.SizeBytes = remainingSize;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            coordinator.Release();
        }
    }

    /// <summary>执行Trash Rooms的具体处理。</summary>
    public async Task TrashRoomsAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken)
    {
        var ids = roomIds.ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var recordings = await db.CameraRecordings.Include(item => item.Segments)
            .Where(item => ids.Contains(item.RoomId)).ToListAsync(cancellationToken);
        if (recordings.Any(item => item.Status == CameraRecordingStatus.Recording))
            throw new ConflictException("请先停止正在进行的录像，再删除教室或导入配置。");
        var rooms = (await roomCatalog.FindManyAsync(ids, cancellationToken))
            .ToDictionary(room => room.Id);
        foreach (var recording in recordings)
        {
            await EnsureNoUntrackedFilesAsync(db, recording, cancellationToken);
            if (!rooms.TryGetValue(recording.RoomId, out var room))
                throw new ConflictException("录像关联的教室不存在，无法安全移入回收站。");
            foreach (var segment in recording.Segments)
                db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room));
        }
        db.CameraRecordings.RemoveRange(recordings);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>执行Ensure No Untracked Files的具体处理。</summary>
    private async Task EnsureNoUntrackedFilesAsync(
        MediaDbContext db, CameraRecording recording, CancellationToken cancellationToken)
    {
        // directory：本次使用的目录。
        var directory = GetSessionDirectory(recording);
        if (!Directory.Exists(directory))
            return;
        // comparison：保存comparison值。
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // known：保存known值。
        var known = recording.Segments.Select(segment => segment.FileName).ToHashSet(comparison);
        // trashed：保存trashed值。
        var trashed = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .Select(item => item.FileName).ToListAsync(cancellationToken);
        known.UnionWith(trashed);
        if (Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Any(file => !known.Contains(Path.GetRelativePath(directory, file).Replace('\\', '/'))))
            throw new ConflictException("录像目录中存在未登记的文件，请先检查并处理后再删除。");
    }

    /// <summary>执行To Trash的具体处理。</summary>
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

    /// <summary>获取Trash Retention Days。</summary>
    public async Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // settings：异步操作返回的 当前加载或待保存的设置。
        var settings = await db.MediaSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == MediaSettings.SingletonId, cancellationToken);
        return settings?.RecordingTrashRetentionDays ?? SiteSettings.DefaultRecordingTrashRetentionDays;
    }

    /// <summary>设置Trash Retention Days。</summary>
    public async Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken)
    {
        if (days is < 1 or > 3650)
            throw new ArgumentException("录像回收站保留天数需为 1–3650 天。");
        await coordinator.RunExclusiveAsync(async () =>
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // settings：异步操作返回的 当前加载或待保存的设置。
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

    /// <summary>列出Trash。</summary>
    public async Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // days：保存days值。
        var days = await GetTrashRetentionDaysAsync(cancellationToken);
        // items：异步操作返回的 本次读取或待处理的集合。
        var items = await db.TrashedRecordingSegments.AsNoTracking()
            .OrderByDescending(item => item.DeletedAtUtc).ToListAsync(cancellationToken);
        // roomIds：保存room Ids值。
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

    /// <summary>执行Restore Trash的具体处理。</summary>
    public async Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken)
    {
        return await coordinator.RunExclusiveAsync(async () =>
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // item：异步操作返回的 本次正在处理的集合元素。
            var item = await db.TrashedRecordingSegments.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new KeyNotFoundException("回收站录像不存在。");
            if (!access.IsAdmin && item.DeletedByUserId != access.UserId)
                return false;
            if (await roomCatalog.FindAsync(item.RoomId, cancellationToken) is null)
                throw new ConflictException("原教室已删除，无法恢复录像。");
            // sessionDirectory：保存session Directory值。
            var sessionDirectory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
            if (ExistingSegmentPath(sessionDirectory, item.FileName) is null)
                throw new KeyNotFoundException("录像文件不存在，无法恢复。");
            // recording：异步操作返回的 当前录像对象。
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

    public async Task<MediaDownload> OpenTrashDownloadAsync(
        Guid id, CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // item：异步操作返回的 本次正在处理的集合元素。
        var item = await db.TrashedRecordingSegments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("回收站录像不存在。");
        // directory：本次使用的目录。
        var directory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        // path：文件或资源的完整路径。
        var path = ExistingSegmentPath(directory, item.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在。");
        return new MediaDownload(OpenFile(path), Path.GetFileName(path));
    }

    /// <summary>执行删除Trash处理。</summary>
    public async Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken)
    {
        await coordinator.RunExclusiveAsync(() => DeleteTrashCoreAsync(id, cancellationToken), cancellationToken);
    }

    /// <summary>执行Clear Trash的具体处理。</summary>
    public async Task ClearTrashAsync(CancellationToken cancellationToken)
    {
        await coordinator.RunExclusiveAsync(async () =>
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // ids：保存ids值。
            var ids = await db.TrashedRecordingSegments.AsNoTracking()
                .OrderBy(item => item.DeletedAtUtc)
                .Select(item => item.Id).ToListAsync(cancellationToken);
            // id：当前循环迭代出的元素。
            foreach (var id in ids)
                await DeleteTrashCoreAsync(id, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>执行删除Trash Core处理。</summary>
    private async Task<bool> DeleteTrashCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // item：异步操作返回的 本次正在处理的集合元素。
        var item = await db.TrashedRecordingSegments.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("回收站录像不存在。");
        // directory：本次使用的目录。
        var directory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        // path：文件或资源的完整路径。
        var path = SegmentPath(directory, item.FileName)
            ?? throw new InvalidOperationException("回收站录像路径无效。");
        // comparison：保存comparison值。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // live：保存live值。
        var live = await db.CameraRecordingSegments.Include(segment => segment.Recording).AsNoTracking()
            .ToListAsync(cancellationToken);
        // otherTrash：保存other Trash值。
        var otherTrash = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(segment => segment.Id != id).ToListAsync(cancellationToken);
        // shared：保存shared值。
        var shared = live.Any(segment => segment.Recording is not null && string.Equals(
                SegmentPath(GetSessionDirectory(segment.Recording), segment.FileName), path, comparison)) ||
            otherTrash.Any(segment => string.Equals(
                SegmentPath(GetSessionDirectory(segment.StorageRoot, segment.DirectoryName), segment.FileName), path, comparison));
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

    /// <summary>执行Purge Expired Trash的具体处理。</summary>
    public async Task PurgeExpiredTrashAsync(CancellationToken cancellationToken)
    {
        await coordinator.RunExclusiveAsync(async () =>
        {
            // days：保存days值。
            var days = await GetTrashRetentionDaysAsync(cancellationToken);
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // cutoff：保存cutoff值。
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
            // ids：保存ids值。
            var ids = await db.TrashedRecordingSegments.AsNoTracking()
                .Where(item => item.DeletedAtUtc <= cutoff).Select(item => item.Id).ToListAsync(cancellationToken);
            // id：当前循环迭代出的元素。
            foreach (var id in ids)
            {
                try
                {
                    await DeleteTrashCoreAsync(id, cancellationToken);
                }
                // exception：当前捕获并用于诊断的异常对象。
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "Failed to purge trashed recording segment {SegmentId}; it will be retried.", id);
                }
            }
            return true;
        }, cancellationToken);
    }

    public async Task<MediaDownload> OpenDownloadAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        bool preview,
        CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // segment：异步操作返回的 录像或时间段中的一个片段。
        var segment = await db.CameraRecordingSegments.AsNoTracking()
            .Include(item => item.Recording)
            .SingleOrDefaultAsync(
                item => item.Id == segmentId &&
                        item.RecordingId == recordingId &&
                        item.Recording != null &&
                        item.Recording.RoomId == roomId,
                cancellationToken)
            ?? throw new KeyNotFoundException("录像片段不存在，可能已被删除。");
        // sessionDirectory：保存session Directory值。
        var sessionDirectory = GetSessionDirectory(segment.Recording!);
        // fullPath：规范化后的完整路径。
        var fullPath = ExistingSegmentPath(sessionDirectory, segment.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在，可能已被清理。");
        var content = preview
            ? await previews.OpenAsync(fullPath, cancellationToken)
            : OpenFile(fullPath);
        return new MediaDownload(content, Path.GetFileName(fullPath));
    }

    private static FileStream OpenFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.RandomAccess);

    /// <summary>执行Existing Segment Path的具体处理。</summary>
    private static string? ExistingSegmentPath(string sessionDirectory, string fileName)
    {
        // fullPath：规范化后的完整路径。
        var fullPath = SegmentPath(sessionDirectory, fileName);
        return fullPath is not null && File.Exists(fullPath) ? fullPath : null;
    }

    /// <summary>执行Segment Path的具体处理。</summary>
    private static string? SegmentPath(string sessionDirectory, string fileName)
    {
        // fullPath：规范化后的完整路径。
        var fullPath = Path.GetFullPath(Path.Combine(sessionDirectory, fileName));
        // fullSessionDirectory：保存full Session Directory值。
        var fullSessionDirectory = Path.GetFullPath(sessionDirectory).TrimEnd(Path.DirectorySeparatorChar) +
                                   Path.DirectorySeparatorChar;
        // comparison：保存comparison值。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullSessionDirectory, comparison) ? fullPath : null;
    }

    /// <summary>执行Legacy Root Directory的具体处理。</summary>
    private string LegacyRootDirectory()
    {
        // configured：从配置中读取的值。
        var configured = configuration["Camera:RecordingRoot"];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "data", "recordings")
            : Path.GetFullPath(configured);
    }

    /// <summary>执行Recording Root Directory的具体处理。</summary>
    private string RecordingRootDirectory()
    {
        // configured：从配置中读取的值。
        var configured = configuration["RecordingStorage:Root"];
        if (string.IsNullOrWhiteSpace(configured))
            configured = configuration["Camera:RecordingRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());

        // connectionString：保存connection String值。
        var connectionString = configuration.GetConnectionString("RoomControl");
        // dataSource：保存data Source值。
        var dataSource = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : new SqliteConnectionStringBuilder(connectionString).DataSource;
        // directory：本次使用的目录。
        var directory = string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:"
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        return Path.Combine(directory, "recordings");
    }

    /// <summary>获取Session Directory。</summary>
    private string GetSessionDirectory(CameraRecording recording) =>
        GetSessionDirectory(recording.StorageRoot ?? LegacyRootDirectory(), recording.DirectoryName);

    /// <summary>获取Session Directory。</summary>
    private static string GetSessionDirectory(string root, string directoryName)
    {
        // fullRoot：保存根目录。
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        // fullSession：保存full Session值。
        var fullSession = Path.GetFullPath(Path.Combine(fullRoot, directoryName));
        // relative：相对于迁移根目录的相对路径。
        var relative = Path.GetRelativePath(fullRoot, fullSession);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative == ".")
            throw new InvalidOperationException("录像目录配置无效。");
        // fullSession：保存full Session值。
        return fullSession;
    }

    /// <summary>执行构造Record Path处理。</summary>
    internal static string BuildRecordPath(string sessionDirectory, Room room)
    {
        ValidateRecordingPath(sessionDirectory);
        static string SafeName(string value)
        {
            // result：新创建的 本次操作产生的结果。
            var result = new StringBuilder();
            // rune：当前循环迭代出的元素。
            foreach (var rune in value.EnumerateRunes())
            {
                if (Rune.IsControl(rune) || (rune.IsAscii && "<>:\"/\\|?*%.".Contains((char)rune.Value)))
                    result.Append('_');
                else
                    result.Append(rune.ToString());
            }
            // name：用于匹配或展示的名称。
            var name = result.ToString().Trim().TrimEnd('.');
            return name.Length == 0 ? "_" : name;
        }

        // prefix：保存prefix值。
        var prefix = $"{SafeName(room.Building)}_{SafeName(room.Floor)}_{SafeName(room.Name)}";
        if (Encoding.UTF8.GetByteCount(prefix + "_2000-01-01_00-00-00-000000.mp4") > 255)
            throw new ArgumentException("楼栋、楼层和教室名称组合过长，无法创建录像文件。");
        return Path.Combine(sessionDirectory, "%path", $"{prefix}_%Y-%m-%d_%H-%M-%S-%f");
    }

    /// <summary>验证Recording Path是否满足约束。</summary>
    private static void ValidateRecordingPath(string path)
    {
        if (path.Contains('%'))
            throw new ArgumentException("录像目录不能包含 %，请使用其他路径。");
    }

    /// <summary>执行Scan Segments的具体处理。</summary>
    private async Task<long> ScanSegmentsAsync(
        MediaDbContext db,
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
        // existingSegments：保存existing Segments值。
        var existingSegments = await db.CameraRecordingSegments
            .AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .ToListAsync(cancellationToken);
        // changed：保存布尔控制状态。
        var changed = false;
        // totalSize：保存total Size值。
        var totalSize = 0L;
        // scannedSegments：保存scanned Segments值。
        var scannedSegments = new List<CameraRecordingSegment>();
        // file：当前循环迭代出的元素。
        foreach (var file in Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories)
                     .Where(file => string.Equals(Path.GetExtension(file), ".mp4", StringComparison.OrdinalIgnoreCase)))
        {
            // relative：相对于迁移根目录的相对路径。
            var relative = Path.GetRelativePath(sessionDirectory, file).Replace('\\', '/');
            // info：保存info值。
            var info = new FileInfo(file);
            totalSize += info.Length;
            // existing：保存existing值。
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
                // start：保存start值。
                var start = RecordingSegmentTiming.ReadStart(relative, TimeZoneInfo.Local);
                if (!start.HasValue)
                    logger.LogWarning("无法从录像文件名确定片段开始时间，使用录像会话开始时间：{FileName}", relative);
                // segment：新创建的 录像或时间段中的一个片段。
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
        // totalSize：保存total Size值。
        return totalSize;
    }

    /// <summary>执行Log Segment Diagnostics的具体处理。</summary>
    internal static void LogSegmentDiagnostics(
        ILogger logger,
        CameraRecording recording,
        IEnumerable<CameraRecordingSegment> segments)
    {
        // ordered：保存ordered值。
        var ordered = segments
            .Select(segment => (Segment: segment, Start: RecordingSegmentTiming.ReadStart(segment.FileName, TimeZoneInfo.Local)))
            .OrderBy(item => item.Start)
            .ToArray();
        if (ordered.Length == 0)
            logger.LogWarning("Camera recording has no MP4 segments. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                recording.RoomId, recording.Id);

        // coveredThrough：保存covered Through值。
        CameraRecordingSegment? coveredThrough = null;
        foreach (var (segment, start) in ordered)
        {
            // end：保存end值。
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

    /// <summary>表示To Response对应的数据。</summary>
    private CameraRecordingResponse ToResponse(CameraRecording item)
    {
        // segments：待处理或已查询的录像片段集合。
        var segments = item.Segments.Select(segment =>
        {
            // start：保存start值。
            var start = segment.StartedAtUtc;
            // end：保存end值。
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

    private static bool MatchesLocation(string value, string requested, string unassignedLabel)
    {
        var normalized = value.Trim();
        return normalized == requested ||
               (requested == unassignedLabel && normalized.Length == 0);
    }
}
