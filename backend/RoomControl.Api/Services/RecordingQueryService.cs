using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>读取录像列表、教室录像状态与片段下载流，并转换为接口响应。</summary>
internal sealed class RecordingQueryService(
    IDbContextFactory<MediaDbContext> dbFactory,
    IMediaRoomCatalog roomCatalog,
    RecordingStorageLayout layout,
    RecordingPreviewService previews,
    ILogger logger)
{
    /// <summary>单次录像列表最多返回的最新会话数，避免长期运行后一次加载全部历史与分段。</summary>
    private const int MaxListedRecordings = 1000;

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
        var sessionDirectory = layout.GetSessionDirectory(segment.Recording!);
        var fullPath = RecordingStorageLayout.ExistingSegmentPath(sessionDirectory, segment.FileName)
            ?? throw new KeyNotFoundException("录像文件不存在，可能已被清理。");
        var content = preview
            ? await previews.OpenAsync(fullPath, cancellationToken)
            : RecordingStorageLayout.OpenFile(fullPath);
        return new MediaDownload(content, Path.GetFileName(fullPath));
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
                        RecordingStorageLayout.ExistingSegmentPath(layout.GetSessionDirectory(item), segment.FileName),
                        start,
                        logger);
                }
                else
                {
                    logger.LogWarning("无法从录像文件名确定片段时间，使用录像会话开始时间：{FileName}", segment.FileName);
                    end = null;
                }
            }
            else if (!end.HasValue)
                end = RecordingSegmentTiming.ReadEnd(
                    RecordingStorageLayout.ExistingSegmentPath(layout.GetSessionDirectory(item), segment.FileName),
                    start,
                    logger);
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
