using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using System.Text;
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
/// 摄像头录像会话管理：启动/停止/对账录像、扫描并登记 MP4 片段、删除与回收站恢复。
/// 所有改动录像状态或文件的公开操作都通过 <see cref="MediaOperationCoordinator"/> 串行执行；
/// 内部不自行加锁的辅助方法必须在调用方已持有协调器的情况下调用。
/// </summary>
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
    /// <summary>单次录像列表最多返回的最新会话数，避免长期运行后一次加载全部历史与分段。</summary>
    private const int MaxListedRecordings = 1000;
    /// <summary>单次回收站列表最多返回的最新条目数。</summary>
    private const int MaxListedTrashItems = 1000;

    /// <summary>按楼栋、楼层、教室与开始时间筛选录像会话列表。</summary>
    /// <param name="building">楼栋名称筛选，空表示不限；特殊值“未分配楼栋”匹配空楼栋。</param>
    /// <param name="floor">楼层名称筛选，空表示不限；特殊值“未分配楼层”匹配空楼层。</param>
    /// <param name="roomId">教室主键筛选。</param>
    /// <param name="startUtc">录像开始时间下界（含）。</param>
    /// <param name="endUtc">录像开始时间上界（不含）。</param>
    /// <param name="access">当前用户标识及管理员标志，用于计算可否删除。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按开始时间倒序排列的录像列表。</returns>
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
        var query = db.CameraRecordings.AsNoTracking().AsQueryable();
        if (roomId.HasValue)
            query = query.Where(item => item.RoomId == roomId.Value);
        if (startUtc.HasValue)
            query = query.Where(item => item.StartedAtUtc >= startUtc.Value);
        if (endUtc.HasValue)
            query = query.Where(item => item.StartedAtUtc < endUtc.Value);

        // 先只读取涉及到的教室目录，把楼栋/楼层筛选下推到数据库条件，再只加载命中房间的最新会话及分段。
        var roomIdsWithRecordings = await query.Select(item => item.RoomId)
            .Distinct().ToListAsync(cancellationToken);
        var rooms = (await roomCatalog.FindManyAsync(roomIdsWithRecordings, cancellationToken))
            .ToDictionary(room => room.Id);
        var filteredRoomIds = rooms.Values
            .Where(room => string.IsNullOrEmpty(building) ||
                MatchesLocation(room.Building, building, "未分配楼栋"))
            .Where(room => string.IsNullOrEmpty(floor) ||
                MatchesLocation(room.Floor, floor, "未分配楼层"))
            .Select(room => room.Id)
            .ToArray();
        if (filteredRoomIds.Length == 0)
            return [];

        var recordings = await query
            .Where(item => filteredRoomIds.Contains(item.RoomId))
            .Include(item => item.Segments)
            .OrderByDescending(item => item.StartedAtUtc)
            .Take(MaxListedRecordings)
            .ToListAsync(cancellationToken);
        return recordings.Select(item =>
        {
            var room = rooms[item.RoomId];
            return new CameraRecordingListItemResponse(
                item.RoomId,
                room.Name,
                room.Building,
                room.Floor,
                // 正在录像的会话不可删除；非管理员只能删除自己发起的录像。
                item.Status != CameraRecordingStatus.Recording &&
                (access.IsAdmin || item.OwnerUserId == access.UserId),
                ToResponse(item));
        }).ToArray();
    }

    /// <summary>读取教室当前录像状态及该教室全部录像会话（含片段）。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>包含进行中会话标识、开始时间与历史会话列表的状态响应。</returns>
    public async Task<CameraRecordingStatusResponse> GetStatusAsync(
        Guid roomId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // 同一教室同一时刻最多一个 Recording 状态会话，按开始时间倒序取最新。
        var active = await db.CameraRecordings.AsNoTracking()
            .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
            .OrderByDescending(item => item.StartedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        var items = await db.CameraRecordings.AsNoTracking()
            .Include(item => item.Segments)
            .Where(item => item.RoomId == roomId)
            .OrderByDescending(item => item.StartedAtUtc)
            .Take(MaxListedRecordings)
            .ToListAsync(cancellationToken);
        return new CameraRecordingStatusResponse(
            active is not null,
            active?.Id,
            active?.StartedAtUtc,
            items.Select(ToResponse).ToArray());
    }

    /// <summary>返回当前正在录像的教室主键集合，供实时状态推送等场景使用。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>去重后的教室主键数组。</returns>
    public async Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.CameraRecordings.AsNoTracking()
            .Where(recording => recording.Status == CameraRecordingStatus.Recording)
            .Select(recording => recording.RoomId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
    }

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
        CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var room = await roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            if (await db.CameraRecordings.AnyAsync(
                    item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording,
                    cancellationToken))
                throw new ConflictException("该教室正在录像，请先停止录制。");

            // 每次录制使用独立会话目录 {roomId}/{sessionId}，目录名写入数据库供后续定位片段。
            var sessionId = Guid.NewGuid();
            var directoryName = $"{roomId:N}/{sessionId:N}";
            var root = RecordingRootDirectory();
            var sessionDirectory = GetSessionDirectory(root, directoryName);
            var recordPath = BuildRecordPath(sessionDirectory, room);
            Directory.CreateDirectory(sessionDirectory);
            // 旧配置只保存 Host/Channel/Stream，按约定规则拼出 RTSP 地址。
            var rtspUrl = room.CameraRtspUrl.Length > 0
                ? room.CameraRtspUrl
                : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream);
            try
            {
                // 数据库中保存的是加密密码，发给 MediaMTX 前解密；旧版明文会原样返回。
                var cameraPassword = secretProtector.Unprotect(room.CameraPassword);
                // 先确保预览路径已按当前摄像头配置存在，独立录像路径通过 MediaMTX 本机 RTSP 中转读取它。
                await mediaMtx.SetPathAsync(
                    roomId,
                    rtspUrl,
                    room.CameraUsername,
                    cameraPassword,
                    cancellationToken);
                await mediaMtx.SetRecordingAsync(roomId, recordPath, relayToken, cancellationToken);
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
        await coordinator.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (await roomCatalog.FindAsync(roomId, cancellationToken) is null)
                throw new KeyNotFoundException("教室不存在，可能已被删除。");
            var recording = await db.CameraRecordings
                .AsNoTracking()
                .Where(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording)
                .OrderByDescending(item => item.StartedAtUtc)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException("该教室当前没有正在进行的录像。");
            if (!access.IsAdmin && recording.OwnerUserId != access.UserId)
                return null;
            var sessionDirectory = GetSessionDirectory(recording);
            // 先确认 MediaMTX 中运行的仍是本会话，再停止；停止失败视为会话异常终止。
            var active = await mediaMtx.IsRecordingAsync(roomId, sessionDirectory, cancellationToken);
            if (active)
                active = await mediaMtx.StopRecordingAsync(roomId, cancellationToken);
            if (!active)
                logger.LogWarning(
                    "Camera recording configuration is missing or no longer matches the session when stopping. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                    roomId, recording.Id);
            // 给 MediaMTX 少量时间完成当前分片文件落盘与关闭，避免扫描到未写完的文件。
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

    /// <summary>对账：把数据库中仍为 Recording、但 MediaMTX 已无对应录制的会话纠偏为 Failed 并扫描残留片段。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次被纠偏的会话数量。</returns>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        await coordinator.WaitAsync(cancellationToken);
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
                // MediaMTX 侧配置丢失/会话不匹配：无法再继续录制，按失败结束并收拢已有片段。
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
            coordinator.Release();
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
        var size = await ScanSegmentsAsync(db, recording, sessionDirectory, cancellationToken);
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
        logger.LogInformation(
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
        await coordinator.WaitAsync(cancellationToken);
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
            var room = await roomCatalog.FindAsync(roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            // 片段记录保留原文件引用，文件本身继续留在磁盘上由回收站管理。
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
        await coordinator.WaitAsync(cancellationToken);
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

            // SegmentPath 会校验路径不越出会话目录；路径无效说明数据库记录被篡改或损坏。
            var path = SegmentPath(GetSessionDirectory(recording), segment.FileName)
                ?? throw new InvalidOperationException("录像片段路径无效。");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // 多个片段可能引用同一物理文件，单独删除其一会导致其他片段失效，因此拒绝。
            if (recording.Segments.Any(item => item.Id != segment.Id &&
                    string.Equals(SegmentPath(GetSessionDirectory(recording), item.FileName), path, comparison)))
                throw new ConflictException("多个录像片段引用同一文件，无法单独删除。");
            var remainingSize = recording.Segments.Where(item => item.Id != segment.Id).Sum(item => item.SizeBytes);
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

    /// <summary>教室删除或导入配置前，把指定教室的全部录像会话与片段移入回收站。</summary>
    /// <param name="roomIds">待处理教室主键集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ConflictException">存在正在录像的会话、目录中有未登记文件或教室已不存在。</exception>
    /// <remarks>调用方需已持有媒体操作协调器锁（由删除教室接口或配置导入流程保证）。</remarks>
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
        var directory = GetSessionDirectory(recording);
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
            var sessionDirectory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
            if (ExistingSegmentPath(sessionDirectory, item.FileName) is null)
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
        var directory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        var path = ExistingSegmentPath(directory, item.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在。");
        return new MediaDownload(OpenFile(path), Path.GetFileName(path));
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
        var directory = GetSessionDirectory(item.StorageRoot, item.DirectoryName);
        var path = SegmentPath(directory, item.FileName)
            ?? throw new InvalidOperationException("回收站录像路径无效。");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // 同一物理文件可能同时被有效片段、其他回收站条目引用，存在任一引用时只删记录不删文件。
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

    /// <summary>打开录像片段供下载或预览。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="recordingId">录像会话主键。</param>
    /// <param name="segmentId">片段主键。</param>
    /// <param name="preview">true 走预览转码服务，false 直接返回原始文件流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>媒体下载句柄。</returns>
    /// <exception cref="KeyNotFoundException">片段记录或磁盘文件不存在。</exception>
    public async Task<MediaDownload> OpenDownloadAsync(
        Guid roomId,
        Guid recordingId,
        Guid segmentId,
        bool preview,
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
        var content = preview
            ? await previews.OpenAsync(fullPath, cancellationToken)
            : OpenFile(fullPath);
        return new MediaDownload(content, Path.GetFileName(fullPath));
    }

    /// <summary>以共享读方式打开录像文件，允许 MediaMTX 仍在写入或删除文件时读取。</summary>
    private static FileStream OpenFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.RandomAccess);

    /// <summary>返回片段文件的规范路径，路径越界或文件不存在时返回 null。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    /// <param name="fileName">相对会话目录的片段文件名。</param>
    /// <returns>存在的完整文件路径，否则为 null。</returns>
    private static string? ExistingSegmentPath(string sessionDirectory, string fileName)
    {
        var fullPath = SegmentPath(sessionDirectory, fileName);
        return fullPath is not null && File.Exists(fullPath) ? fullPath : null;
    }

    /// <summary>拼接片段完整路径并做目录穿越校验；解析结果不在会话目录内时返回 null。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    /// <param name="fileName">相对会话目录的文件名（可含子目录）。</param>
    /// <returns>位于会话目录内的规范路径；越界时返回 null。</returns>
    private static string? SegmentPath(string sessionDirectory, string fileName)
    {
        var fullPath = Path.GetFullPath(Path.Combine(sessionDirectory, fileName));
        // 通过比较规范化前缀防止 ../ 或绝对路径逃出会话目录。
        var fullSessionDirectory = Path.GetFullPath(sessionDirectory).TrimEnd(Path.DirectorySeparatorChar) +
                                   Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullSessionDirectory, comparison) ? fullPath : null;
    }

    /// <summary>旧版配置的录像根目录：Camera:RecordingRoot，未配置时为内容根目录下 data/recordings。</summary>
    /// <returns>录像根目录完整路径。</returns>
    private string LegacyRootDirectory()
    {
        var configured = configuration["Camera:RecordingRoot"];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "data", "recordings")
            : Path.GetFullPath(configured);
    }

    /// <summary>解析录像根目录：优先 RecordingStorage:Root，其次 Camera:RecordingRoot，否则为数据库所在目录下的 recordings。</summary>
    /// <returns>录像根目录完整路径。</returns>
    private string RecordingRootDirectory()
    {
        var configured = configuration["RecordingStorage:Root"];
        if (string.IsNullOrWhiteSpace(configured))
            configured = configuration["Camera:RecordingRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());

        // 未显式配置时与数据库文件放在一起；内存库或未配置连接串时落在应用目录。
        var connectionString = configuration.GetConnectionString("RoomControl");
        var dataSource = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : new SqliteConnectionStringBuilder(connectionString).DataSource;
        var directory = string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:"
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        return Path.Combine(directory, "recordings");
    }

    /// <summary>由录像记录得到会话目录完整路径；旧记录没有 StorageRoot 时回退旧版根目录。</summary>
    /// <param name="recording">录像会话。</param>
    /// <returns>会话目录完整路径。</returns>
    private string GetSessionDirectory(CameraRecording recording) =>
        GetSessionDirectory(recording.StorageRoot ?? LegacyRootDirectory(), recording.DirectoryName);

    /// <summary>拼接并校验会话目录，拒绝跳出存储根目录的路径。</summary>
    /// <param name="root">录像存储根目录。</param>
    /// <param name="directoryName">相对根目录的会话目录名（{roomId}/{sessionId}）。</param>
    /// <returns>会话目录完整路径。</returns>
    /// <exception cref="InvalidOperationException">目录名解析后指向根目录本身或外部时抛出。</exception>
    private static string GetSessionDirectory(string root, string directoryName)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullSession = Path.GetFullPath(Path.Combine(fullRoot, directoryName));
        // 相对路径不能是 ..、以 .. 开头或 .，确保会话目录严格位于根目录之下。
        var relative = Path.GetRelativePath(fullRoot, fullSession);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative == ".")
            throw new InvalidOperationException("录像目录配置无效。");
        return fullSession;
    }

    /// <summary>构造供 MediaMTX 使用的录像文件路径模板，并对楼栋/楼层/教室名称做文件系统安全转义。</summary>
    /// <param name="sessionDirectory">会话目录完整路径。</param>
    /// <param name="room">教室信息。</param>
    /// <returns>片段目录 <c>%path</c> 下的文件名模板（含 <c>%Y</c> 等时间占位符）。</returns>
    /// <exception cref="ArgumentException">会话目录包含 % 占位符，或名称组合后超过文件名长度限制。</exception>
    internal static string BuildRecordPath(string sessionDirectory, Room room)
    {
        ValidateRecordingPath(sessionDirectory);
        static string SafeName(string value)
        {
            var result = new StringBuilder();
            // 控制字符与文件名非法字符（含路径分隔符、% 和时间占位符点号）统一替换为下划线，
            // 防止路径穿越或与 MediaMTX 的 strftime 占位符冲突。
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

        // 前缀包含楼栋/楼层/教室名，按典型时间戳长度预留空间后校验不超过 255 字节上限。
        var prefix = $"{SafeName(room.Building)}_{SafeName(room.Floor)}_{SafeName(room.Name)}";
        if (Encoding.UTF8.GetByteCount(prefix + "_2000-01-01_00-00-00-000000.mp4") > 255)
            throw new ArgumentException("楼栋、楼层和教室名称组合过长，无法创建录像文件。");
        return Path.Combine(sessionDirectory, "%path", $"{prefix}_%Y-%m-%d_%H-%M-%S-%f");
    }

    /// <summary>校验录像路径不含 %，避免与 MediaMTX 的 %path/%Y 等占位符冲突。</summary>
    /// <param name="path">待校验路径。</param>
    private static void ValidateRecordingPath(string path)
    {
        if (path.Contains('%'))
            throw new ArgumentException("录像目录不能包含 %，请使用其他路径。");
    }

    /// <summary>扫描会话目录下的 MP4 片段：登记新片段、同步文件大小变化，并返回会话总字节数。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="recording">所属录像会话。</param>
    /// <param name="sessionDirectory">会话目录完整路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>会话目录下所有 MP4 文件的总大小；目录缺失时为 0。</returns>
    /// <remarks>片段开始时间从文件名中的时间戳解析，解析失败时退回会话开始时间。</remarks>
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
        var existingSegments = await db.CameraRecordingSegments
            .AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .ToListAsync(cancellationToken);
        // 只有新增片段或文件大小变化时才需要写库。
        var changed = false;
        var totalSize = 0L;
        var scannedSegments = new List<CameraRecordingSegment>();
        foreach (var file in Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories)
                     .Where(file => string.Equals(Path.GetExtension(file), ".mp4", StringComparison.OrdinalIgnoreCase)))
        {
            // 数据库统一保存以 / 分隔的相对路径，保证跨平台一致。
            var relative = Path.GetRelativePath(sessionDirectory, file).Replace('\\', '/');
            var info = new FileInfo(file);
            totalSize += info.Length;
            var existing = existingSegments.FirstOrDefault(item =>
                string.Equals(item.FileName, relative, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.SizeBytes != info.Length)
                {
                    // 片段仍在写入时大小会增长，直接按主键更新大小字段，避免加载整个实体。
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

    /// <summary>输出片段时序诊断日志，并按文件名时间与估算结束时间检测可能的录像空档。</summary>
    /// <param name="logger">日志记录器。</param>
    /// <param name="recording">录像会话。</param>
    /// <param name="segments">待诊断的片段集合。</param>
    internal static void LogSegmentDiagnostics(
        ILogger logger,
        CameraRecording recording,
        IEnumerable<CameraRecordingSegment> segments)
    {
        // 按文件名解析出的开始时间排序，文件名无法解析的片段排在最前。
        var ordered = segments
            .Select(segment => (Segment: segment, Start: RecordingSegmentTiming.ReadStart(segment.FileName, TimeZoneInfo.Local)))
            .OrderBy(item => item.Start)
            .ToArray();
        if (ordered.Length == 0)
            logger.LogWarning("Camera recording has no MP4 segments. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                recording.RoomId, recording.Id);

        // coveredThrough 表示已覆盖时间段的最后一段；只有能估算结束时间的片段才参与空档判断。
        CameraRecordingSegment? coveredThrough = null;
        foreach (var (segment, start) in ordered)
        {
            // 仅当片段开始时间确实来自文件名时才信任其结束时间，否则无法估算覆盖范围。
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

    /// <summary>把录像实体转换为响应 DTO；首个片段若文件名带时间则用文件名时间校正展示起止时间。</summary>
    /// <param name="item">已加载 Segments 的录像会话。</param>
    /// <returns>录像会话响应。</returns>
    private CameraRecordingResponse ToResponse(CameraRecording item)
    {
        var segments = item.Segments.Select(segment =>
        {
            var start = segment.StartedAtUtc;
            var end = segment.EndedAtUtc;
            // 历史上首个片段可能被错误地记录为会话开始时间，此时优先按文件名中的时间戳恢复真实起点。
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

    /// <summary>比较楼栋/楼层名称；请求特殊标签（如“未分配楼栋”）时匹配空值。</summary>
    private static bool MatchesLocation(string value, string requested, string unassignedLabel)
    {
        var normalized = value.Trim();
        return normalized == requested ||
               (requested == unassignedLabel && normalized.Length == 0);
    }
}
