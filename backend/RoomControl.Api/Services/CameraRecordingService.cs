using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>携带录像查询或操作所需的用户标识及管理员标志。</summary>
/// <param name="UserId">当前用户主键。</param>
/// <param name="IsAdmin">是否管理员；管理员可管理所有用户的录像与回收站条目。</param>
public readonly record struct RecordingAccess(Guid UserId, bool IsAdmin);

/// <summary>
/// 摄像头录像会话管理：启动/停止/对账录像、结束会话并收拢片段、删除录像与片段。
/// 查询与回收站职责分别委托给 <see cref="RecordingQueryService"/> 与 <see cref="RecordingTrashService"/>。
/// 所有改动录像状态或文件的公开操作都通过 <see cref="MediaOperationCoordinator"/> 串行执行；
/// 内部不自行加锁的辅助方法必须在调用方已持有协调器的情况下调用。
/// </summary>
public sealed class CameraRecordingService : IMediaService
{
    private readonly IDbContextFactory<MediaDbContext> _dbFactory;
    private readonly IMediaRoomCatalog _roomCatalog;
    private readonly MediaMtxClient _mediaMtx;
    private readonly ICameraSecretProtector _secretProtector;
    private readonly MediaOperationCoordinator _coordinator;
    private readonly ILogger<CameraRecordingService> _logger;
    private readonly RecordingStorageLayout _layout;
    private readonly RecordingSegmentScanner _scanner;
    private readonly RecordingQueryService _queries;
    private readonly RecordingTrashService _trash;

    /// <summary>创建录像服务并装配查询、片段扫描与回收站协作组件。</summary>
    public CameraRecordingService(
        IDbContextFactory<MediaDbContext> dbFactory,
        IMediaRoomCatalog roomCatalog,
        MediaMtxClient mediaMtx,
        ICameraSecretProtector secretProtector,
        IConfiguration configuration,
        IHostEnvironment environment,
        RecordingPreviewService previews,
        MediaOperationCoordinator coordinator,
        ILogger<CameraRecordingService> logger)
    {
        _dbFactory = dbFactory;
        _roomCatalog = roomCatalog;
        _mediaMtx = mediaMtx;
        _secretProtector = secretProtector;
        _coordinator = coordinator;
        _logger = logger;
        _layout = new RecordingStorageLayout(configuration, environment);
        _scanner = new RecordingSegmentScanner(logger);
        _queries = new RecordingQueryService(dbFactory, roomCatalog, _layout, previews, logger);
        _trash = new RecordingTrashService(dbFactory, roomCatalog, coordinator, _layout, logger);
    }

    /// <summary>按楼栋、楼层、教室与开始时间筛选录像会话列表。</summary>
    public Task<IReadOnlyList<CameraRecordingListItemResponse>> ListAsync(
        string? building,
        string? floor,
        Guid? roomId,
        DateTimeOffset? startUtc,
        DateTimeOffset? endUtc,
        RecordingAccess access,
        CancellationToken cancellationToken) =>
        _queries.ListAsync(building, floor, roomId, startUtc, endUtc, access, cancellationToken);

    /// <summary>读取教室当前录像状态及该教室全部录像会话（含片段）。</summary>
    public Task<CameraRecordingStatusResponse> GetStatusAsync(
        Guid roomId,
        CancellationToken cancellationToken) =>
        _queries.GetStatusAsync(roomId, cancellationToken);

    /// <summary>返回当前正在录像的教室主键集合，供实时状态推送等场景使用。</summary>
    public Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken) =>
        _queries.GetRecordingRoomIdsAsync(cancellationToken);

    /// <summary>读取回收站片段对应的教室位置与原始文件名，用于审计日志目标解析。</summary>
    public Task<TrashAuditInfo?> GetTrashAuditInfoAsync(Guid id, CancellationToken cancellationToken) =>
        _trash.GetTrashAuditInfoAsync(id, cancellationToken);

    /// <summary>为教室启动一次新的录像会话：校验摄像头配置与并发状态，创建会话目录并让 MediaMTX 开始录制。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="actor">发起录像的用户名，用于审计。</param>
    /// <param name="ownerUserId">发起用户主键，非管理员只能删除自己拥有的录像。</param>
    /// <param name="relayToken">录像中转读取令牌，写入 MediaMTX 录像源地址查询串。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>启动后的最新教室录像状态。</returns>
    /// <remarks>
    /// 全程持有媒体操作协调器锁，避免同一教室并发启动或与删除/导入操作交叉。
    /// MediaMTX 配置失败时回滚已创建的会话目录，不写入数据库记录。
    /// </remarks>
    public async Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId,
        string actor,
        Guid ownerUserId,
        string relayToken,
        CancellationToken cancellationToken,
        Guid? cameraId = null)
    {
        await _coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var room = await _roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            RoomCamera? selectedCamera = null;
            if (cameraId is { } requestedCameraId)
            {
                selectedCamera = room.Cameras.SingleOrDefault(camera => camera.Id == requestedCameraId)
                    ?? throw new KeyNotFoundException("摄像头不存在，可能已被删除。");
                if (selectedCamera.RtspUrl.Length == 0)
                    throw new KeyNotFoundException("该摄像头还没有配置 RTSP 地址。");
            }
            else if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
            {
                selectedCamera = RoomCameraResolver.First(room);
            }
            if (selectedCamera is null && room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            if (await db.CameraRecordings.AnyAsync(
                    item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording,
                    cancellationToken))
                throw new ConflictException("该教室正在录像，请先停止录制。");

            // 每次录制使用独立会话目录 {roomId}/{sessionId}，目录名写入数据库供后续定位片段。
            var sessionId = Guid.NewGuid();
            var directoryName = $"{roomId:N}/{sessionId:N}";
            var root = _layout.RecordingRootDirectory();
            var sessionDirectory = RecordingStorageLayout.GetSessionDirectory(root, directoryName);
            var recordPath = RecordingStorageLayout.BuildRecordPath(sessionDirectory, room);
            Directory.CreateDirectory(sessionDirectory);
            // 显式指定摄像头时使用该摄像头配置；否则沿用旧版教室单摄像头字段。
            var rtspUrl = selectedCamera is not null
                ? selectedCamera.RtspUrl
                : room.CameraRtspUrl.Length > 0
                    ? room.CameraRtspUrl
                    : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream);
            var username = selectedCamera?.Username ?? room.CameraUsername;
            try
            {
                // 数据库中保存的是加密密码，发给 MediaMTX 前解密；旧版明文会原样返回。
                var cameraPassword = _secretProtector.Unprotect(
                    selectedCamera?.Password ?? room.CameraPassword);
                // 先确保预览路径已按当前摄像头配置存在，独立录像路径通过 MediaMTX 本机 RTSP 中转读取它。
                await _mediaMtx.SetPathAsync(
                    roomId,
                    rtspUrl,
                    username,
                    cameraPassword,
                    cancellationToken,
                    cameraId);
                await _mediaMtx.SetRecordingAsync(roomId, recordPath, relayToken, cancellationToken, cameraId);
            }
            catch
            {
                // MediaMTX 未接受录制配置时清理刚建立的空会话目录，避免留下孤立目录。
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
            _logger.LogInformation(
                "Camera recording started. RoomId: {RoomId}, RecordingId: {RecordingId}, StartedAtUtc: {StartedAtUtc}.",
                roomId, recording.Id, recording.StartedAtUtc);
            return await _queries.GetStatusAsync(roomId, cancellationToken);
        }
        finally
        {
            _coordinator.Release();
        }
    }

    /// <summary>停止教室当前录像会话：通知 MediaMTX 停止并扫描片段后将会话置为已完成或失败。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="access">当前用户权限；非管理员只能停止自己发起的录像。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>停止后的最新教室录像状态；无权限停止他人录像时返回 null。</returns>
    /// <remarks>
    /// 若 MediaMTX 中当前会话配置已缺失或与记录的会话目录不匹配，说明录制异常中断，
    /// 仍会扫描残留片段并把会话记为 <see cref="CameraRecordingStatus.Failed"/>。
    /// </remarks>
    public async Task<CameraRecordingStatusResponse?> StopAsync(
        Guid roomId,
        RecordingAccess access,
        CancellationToken cancellationToken)
    {
        await _coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            if (await _roomCatalog.FindAsync(roomId, cancellationToken) is null)
                throw new KeyNotFoundException("教室不存在，可能已被删除。");
            var recording = await db.CameraRecordings
                .AsNoTracking()
                .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
                .OrderByDescending(item => item.StartedAtUtc)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException("该教室当前没有正在进行的录像。");
            if (!access.IsAdmin && recording.OwnerUserId != access.UserId)
                return null;
            var sessionDirectory = _layout.GetSessionDirectory(recording);
            // 先确认 MediaMTX 中运行的仍是本会话，再停止；停止失败视为会话异常终止。
            var active = await _mediaMtx.IsRecordingAsync(roomId, sessionDirectory, cancellationToken);
            if (active)
                active = await _mediaMtx.StopRecordingAsync(roomId, cancellationToken);
            if (!active)
                _logger.LogWarning(
                    "Camera recording configuration is missing or no longer matches the session when stopping. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                    roomId, recording.Id);
            // 给 MediaMTX 少量时间完成当前分片文件落盘与关闭，避免扫描到未写完的文件。
            if (active)
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
            await FinishAsync(db, recording, sessionDirectory,
                active ? CameraRecordingStatus.Completed : CameraRecordingStatus.Failed, cancellationToken);
            return await _queries.GetStatusAsync(roomId, cancellationToken);
        }
        finally
        {
            _coordinator.Release();
        }
    }

    /// <summary>对账：把数据库中仍为 Recording、但 MediaMTX 已无对应录制的会话纠偏为 Failed 并扫描残留片段。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次被纠偏的会话数量。</returns>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        await _coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var recordings = await db.CameraRecordings.AsNoTracking()
                .Where(item => item.Status == CameraRecordingStatus.Recording)
                .ToListAsync(cancellationToken);
            var interrupted = 0;
            foreach (var recording in recordings)
            {
                var sessionDirectory = _layout.GetSessionDirectory(recording);
                if (await _mediaMtx.IsRecordingAsync(recording.RoomId, sessionDirectory, cancellationToken))
                    continue;
                // MediaMTX 侧配置丢失/会话不匹配：无法再继续录制，按失败结束并收拢已有片段。
                _logger.LogWarning(
                    "Camera recording configuration is missing or no longer matches the session during reconciliation. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                    recording.RoomId, recording.Id);
                await FinishAsync(db, recording, sessionDirectory, CameraRecordingStatus.Failed, cancellationToken);
                interrupted++;
            }
            return interrupted;
        }
        finally
        {
            _coordinator.Release();
        }
    }

    /// <summary>结束录像会话：先扫描并登记片段，再条件更新会话状态、结束时间与总大小。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="recording">待结束的会话（调用方需已持有媒体操作协调器锁）。</param>
    /// <param name="sessionDirectory">会话目录完整路径。</param>
    /// <param name="status">目标终态（Completed 或 Failed）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ConflictException">更新时会话已不再处于 Recording 状态。</exception>
    /// <remarks>状态更新带 <c>Status == Recording</c> 条件，防止重复停止或并发对账覆盖已结束的会话。</remarks>
    private async Task FinishAsync(
        MediaDbContext db,
        CameraRecording recording,
        string sessionDirectory,
        CameraRecordingStatus status,
        CancellationToken cancellationToken)
    {
        var size = await _scanner.ScanSegmentsAsync(db, recording, sessionDirectory, cancellationToken);
        var endedAtUtc = DateTimeOffset.UtcNow;
        // 条件更新：只有仍处于 Recording 的会话才会被改变，返回 0 说明状态已被其他操作修改。
        var updated = await db.CameraRecordings
            .Where(item => item.Id == recording.Id && item.Status == CameraRecordingStatus.Recording)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.EndedAtUtc, endedAtUtc)
                .SetProperty(item => item.SizeBytes, size),
                cancellationToken);
        if (updated != 1)
            throw new ConflictException("录像状态已被其他操作修改，请刷新后重试。");
        _logger.LogInformation(
            "Camera recording finished. RoomId: {RoomId}, RecordingId: {RecordingId}, Status: {Status}, StartedAtUtc: {StartedAtUtc}, EndedAtUtc: {EndedAtUtc}, SizeBytes: {SizeBytes}.",
            recording.RoomId, recording.Id, status, recording.StartedAtUtc, endedAtUtc, size);
    }

    /// <summary>删除录像会话记录，并把其关联片段转入回收站。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="recordingId">录像会话主键。</param>
    /// <param name="onlyIfEmpty">为 true 时仅允许删除没有任何片段和残留文件的空会话。</param>
    /// <param name="deletedByUserId">执行删除的用户主键，用于回收站权限判断。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>正在录像的会话禁止删除；非空会话删除前会校验目录中没有未登记文件，防止文件脱离数据库追踪。</remarks>
    public async Task DeleteAsync(
        Guid roomId,
        Guid recordingId,
        bool onlyIfEmpty,
        Guid deletedByUserId,
        CancellationToken cancellationToken)
    {
        await _coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var recording = await db.CameraRecordings
                .Include(item => item.Segments)
                .SingleOrDefaultAsync(
                    item => item.Id == recordingId && item.RoomId == roomId,
                    cancellationToken)
                ?? throw new KeyNotFoundException("录像不存在，可能已被删除。");
            if (recording.Status == CameraRecordingStatus.Recording)
                throw new ConflictException("正在录像的会话不能删除，请先停止录制。");

            var sessionDirectory = _layout.GetSessionDirectory(recording);
            // 已转入回收站的片段文件仍可能留在原会话目录中，计算“空会话”时需排除它们。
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
            var room = await _roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            // 片段记录保留原文件引用，文件本身继续留在磁盘上由回收站管理。
            foreach (var segment in recording.Segments)
                db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room, deletedByUserId));
            db.CameraRecordings.Remove(recording);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _coordinator.Release();
        }
    }

    /// <summary>删除单个片段并把其文件引用与元数据转入回收站。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="recordingId">录像会话主键。</param>
    /// <param name="segmentId">片段主键。</param>
    /// <param name="access">当前用户权限；非管理员且非拥有者时返回 false。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实际删除返回 <c>true</c>；无权限返回 <c>false</c>。</returns>
    public async Task<bool> DeleteSegmentAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        RecordingAccess access,
        CancellationToken cancellationToken)
    {
        await _coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var recording = await db.CameraRecordings.Include(item => item.Segments)
                .SingleOrDefaultAsync(item => item.Id == recordingId && item.RoomId == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("录像不存在，可能已被删除。");
            if (!access.IsAdmin && recording.OwnerUserId != access.UserId)
                return false;
            var segment = recording.Segments.SingleOrDefault(item => item.Id == segmentId)
                ?? throw new KeyNotFoundException("录像片段不存在，可能已被删除。");
            if (recording.Status == CameraRecordingStatus.Recording)
                throw new ConflictException("正在录像的会话不能删除片段，请先停止录制。");

            // SegmentPath 会校验路径不越出会话目录；路径无效说明数据库记录被篡改或损坏。
            var path = RecordingStorageLayout.SegmentPath(_layout.GetSessionDirectory(recording), segment.FileName)
                ?? throw new InvalidOperationException("录像片段路径无效。");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // 多个片段可能引用同一物理文件，单独删除其一会导致其他片段失效，因此拒绝。
            if (recording.Segments.Any(item => item.Id != segment.Id &&
                    string.Equals(
                        RecordingStorageLayout.SegmentPath(_layout.GetSessionDirectory(recording), item.FileName),
                        path,
                        comparison)))
                throw new ConflictException("多个录像片段引用同一文件，无法单独删除。");
            var remainingSize = recording.Segments.Where(item => item.Id != segment.Id).Sum(item => item.SizeBytes);
            var room = await _roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room, access.UserId));
            db.CameraRecordingSegments.Remove(segment);
            recording.SizeBytes = remainingSize;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            _coordinator.Release();
        }
    }

    /// <summary>教室删除或导入配置前，把指定教室的全部录像会话与片段移入回收站。</summary>
    /// <param name="roomIds">待处理教室主键集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ConflictException">存在正在录像的会话、目录中有未登记文件或教室已不存在。</exception>
    /// <remarks>调用方需已持有媒体操作协调器锁（由删除教室接口或配置导入流程保证）。</remarks>
    public async Task TrashRoomsAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken)
    {
        var ids = roomIds.ToArray();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var recordings = await db.CameraRecordings.Include(item => item.Segments)
            .Where(item => ids.Contains(item.RoomId)).ToListAsync(cancellationToken);
        if (recordings.Any(item => item.Status == CameraRecordingStatus.Recording))
            throw new ConflictException("请先停止正在进行的录像，再删除教室或导入配置。");
        var rooms = (await _roomCatalog.FindManyAsync(ids, cancellationToken))
            .ToDictionary(room => room.Id);
        foreach (var recording in recordings)
        {
            // 删除教室前必须确认没有未登记文件，否则这些文件将失去数据库追踪。
            await EnsureNoUntrackedFilesAsync(db, recording, cancellationToken);
            if (!rooms.TryGetValue(recording.RoomId, out var room))
                throw new ConflictException("录像关联的教室不存在，无法安全移入回收站。");
            foreach (var segment in recording.Segments)
                db.TrashedRecordingSegments.Add(ToTrash(recording, segment, room));
        }
        db.CameraRecordings.RemoveRange(recordings);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>校验会话目录下的所有文件都已登记为当前片段或已在回收站中，防止删除时遗漏未登记文件。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="recording">录像会话。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ConflictException">发现未登记文件。</exception>
    private async Task EnsureNoUntrackedFilesAsync(
        MediaDbContext db, CameraRecording recording, CancellationToken cancellationToken)
    {
        var directory = _layout.GetSessionDirectory(recording);
        if (!Directory.Exists(directory))
            return;
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = recording.Segments.Select(segment => segment.FileName).ToHashSet(comparison);
        // 片段删除后文件仍保留在原目录，因此回收站中已登记的相对文件名同样视为已知。
        var trashed = await db.TrashedRecordingSegments.AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .Select(item => item.FileName).ToListAsync(cancellationToken);
        known.UnionWith(trashed);
        if (Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Any(file => !known.Contains(Path.GetRelativePath(directory, file).Replace('\\', '/'))))
            throw new ConflictException("录像目录中存在未登记的文件，请先检查并处理后再删除。");
    }

    /// <summary>由录像片段构造回收站记录，保存恢复回收站所需的教室与录像会话元数据快照。</summary>
    /// <param name="recording">所属录像会话。</param>
    /// <param name="segment">待移入回收站的片段。</param>
    /// <param name="room">所属教室（用于保存位置快照）。</param>
    /// <param name="deletedByUserId">删除者用户主键；系统删除时可为 null。</param>
    /// <returns>未持久化的回收站片段实体。</returns>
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
            // 旧记录未保存存储根目录，回退旧版配置值，确保回收站仍能定位原文件。
            StorageRoot = recording.StorageRoot ?? _layout.LegacyRootDirectory(),
            RecordingStatus = recording.Status,
            RecordingStartedAtUtc = recording.StartedAtUtc,
            RecordingEndedAtUtc = recording.EndedAtUtc,
            FileName = segment.FileName,
            SizeBytes = segment.SizeBytes,
            StartedAtUtc = segment.StartedAtUtc,
            EndedAtUtc = segment.EndedAtUtc,
            DeletedAtUtc = DateTimeOffset.UtcNow
        };

    /// <summary>读取录像回收站保留天数，未保存设置时使用默认值。</summary>
    public Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken) =>
        _trash.GetTrashRetentionDaysAsync(cancellationToken);

    /// <summary>设置录像回收站保留天数；在媒体操作互斥锁内写入单例设置。</summary>
    public Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken) =>
        _trash.SetTrashRetentionDaysAsync(days, cancellationToken);

    /// <summary>列出回收站中的录像片段，并计算到期时间与当前用户是否可管理。</summary>
    public Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken) =>
        _trash.ListTrashAsync(access, cancellationToken);

    /// <summary>把回收站片段恢复到原录像会话。</summary>
    public Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken) =>
        _trash.RestoreTrashAsync(id, access, cancellationToken);

    /// <summary>打开回收站片段供下载，返回只读文件流与展示文件名。</summary>
    public Task<MediaDownload> OpenTrashDownloadAsync(Guid id, CancellationToken cancellationToken) =>
        _trash.OpenTrashDownloadAsync(id, cancellationToken);

    /// <summary>永久删除回收站中的单个片段（文件与记录），在媒体操作互斥锁内执行。</summary>
    public Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken) =>
        _trash.DeleteTrashAsync(id, cancellationToken);

    /// <summary>清空录像回收站：按删除时间从旧到新逐个永久删除。</summary>
    public Task ClearTrashAsync(CancellationToken cancellationToken) =>
        _trash.ClearTrashAsync(cancellationToken);

    /// <summary>清理超过回收站保留天数的片段；单个文件删除失败只记日志，留待下次重试。</summary>
    public Task PurgeExpiredTrashAsync(CancellationToken cancellationToken) =>
        _trash.PurgeExpiredTrashAsync(cancellationToken);

    /// <summary>打开录像片段供下载或预览。</summary>
    public Task<MediaDownload> OpenDownloadAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        bool preview,
        CancellationToken cancellationToken) =>
        _queries.OpenDownloadAsync(roomId, recordingId, segmentId, preview, cancellationToken);

    /// <summary>构造供 MediaMTX 使用的录像文件路径模板，并对楼栋/楼层/教室名称做文件系统安全转义。</summary>
    internal static string BuildRecordPath(string sessionDirectory, Room room) =>
        RecordingStorageLayout.BuildRecordPath(sessionDirectory, room);

    /// <summary>输出片段时序诊断日志，并按文件名时间与估算结束时间检测可能的录像空档。</summary>
    internal static void LogSegmentDiagnostics(
        ILogger logger,
        CameraRecording recording,
        IEnumerable<CameraRecordingSegment> segments) =>
        RecordingSegmentScanner.LogSegmentDiagnostics(logger, recording, segments);
}
