using RoomControl.Api.Contracts;

namespace RoomControl.Api.Services;

/// <summary>回收站条目的审计信息快照，保留删除时的楼栋、楼层、教室名与文件名，供后续机房改名或删除后仍能写审计日志。</summary>
/// <param name="Building">录像所属楼栋。</param>
/// <param name="Floor">录像所属楼层。</param>
/// <param name="RoomName">录像所属教室名称。</param>
/// <param name="FileName">回收站分段的文件名。</param>
public sealed record TrashAuditInfo(string Building, string Floor, string RoomName, string FileName);

/// <summary>媒体文件下载结果：提供可读内容流与响应下载文件名。</summary>
/// <param name="Content">媒体文件内容流，调用方负责释放。</param>
/// <param name="FileName">下载响应建议使用的文件名。</param>
public sealed record MediaDownload(Stream Content, string FileName);

/// <summary>媒体录像与回收站操作契约；进程内由 CameraRecordingService 实现，独立媒体服务模式下由 RemoteMediaService 转发到媒体宿主。</summary>
/// <remarks>修改类操作由实现通过 MediaOperationCoordinator 串行化，避免录像状态、回收站与磁盘文件并发冲突。</remarks>
public interface IMediaService
{
    /// <summary>按楼栋、楼层、教室与开始时间范围筛选录像列表。</summary>
    /// <param name="building">楼栋名称筛选，空表示不限。</param>
    /// <param name="floor">楼层名称筛选，空表示不限。</param>
    /// <param name="roomId">教室主键筛选，空表示不限。</param>
    /// <param name="startUtc">录像开始时间下界（含）。</param>
    /// <param name="endUtc">录像开始时间上界（不含）。</param>
    /// <param name="access">请求用户的权限信息，用于计算条目可删除标志。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按开始时间倒序排列的录像列表。</returns>
    /// <remarks>同时提供起止时间且开始时间不早于结束时间时抛出 <see cref="ArgumentException"/>。</remarks>
    Task<IReadOnlyList<CameraRecordingListItemResponse>> ListAsync(
        string? building,
        string? floor,
        Guid? roomId,
        DateTimeOffset? startUtc,
        DateTimeOffset? endUtc,
        RecordingAccess access,
        CancellationToken cancellationToken);

    /// <summary>获取教室当前录制状态与历史录像列表。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>包含是否正在录制、当前会话与全部录像的状态响应。</returns>
    Task<CameraRecordingStatusResponse> GetStatusAsync(Guid roomId, CancellationToken cancellationToken);

    /// <summary>为教室启动录像会话，并记录操作人与录像归属用户。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="actor">执行启动操作的用户名。</param>
    /// <param name="ownerUserId">录像归属用户主键。</param>
    /// <param name="relayToken">服务端签发的录像中转读取令牌，写入 MediaMTX 录像源地址用于鉴权回调校验。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="cameraId">指定录制源摄像头；为空时使用教室传统单摄像头配置。</param>
    /// <returns>启动后的教室录制状态。</returns>
    /// <remarks>教室不存在或未配置摄像头抛出 <see cref="KeyNotFoundException"/>；已在录制抛出 <see cref="ConflictException"/>。</remarks>
    Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId, string actor, Guid ownerUserId, string relayToken, CancellationToken cancellationToken,
        Guid? cameraId = null);

    /// <summary>停止教室当前录像会话，扫描分段并完成会话。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="access">当前用户权限；非管理员只能停止自己发起的录像。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>停止后的教室录制状态；无权限停止他人录像时返回 null。</returns>
    /// <remarks>教室不存在或没有进行中的录像时抛出 <see cref="KeyNotFoundException"/>。</remarks>
    Task<CameraRecordingStatusResponse?> StopAsync(
        Guid roomId, RecordingAccess access, CancellationToken cancellationToken);

    /// <summary>对账数据库中仍标记为录制中、但 MediaMTX 已无对应会话的录像并标记失败。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>被修复的录像会话数量。</returns>
    Task<int> ReconcileAsync(CancellationToken cancellationToken);

    /// <summary>删除录像记录，并将其分段移入回收站。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="recordingId">录像主键。</param>
    /// <param name="onlyIfEmpty">为 true 时仅在录像没有分段且目录不存在未登记文件时允许删除。</param>
    /// <param name="deletedByUserId">执行删除的用户主键，记录到回收站条目用于归属校验。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 这是逻辑删除：分段文件不立即物理删除，而是进入回收站等待恢复或过期清理。正在录制的会话、非空录像
    /// （onlyIfEmpty 为 true 时）或目录中存在未登记文件时抛出 <see cref="ConflictException"/>。
    /// </remarks>
    Task DeleteAsync(
        Guid roomId, Guid recordingId, bool onlyIfEmpty, Guid deletedByUserId, CancellationToken cancellationToken);

    /// <summary>将录像中的单个分段移入回收站，并更新录像总大小。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="recordingId">录像主键。</param>
    /// <param name="segmentId">分段主键。</param>
    /// <param name="access">请求用户权限信息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>无权限（非管理员且非归属者）时返回 false，删除成功返回 true。</returns>
    /// <remarks>正在录制或存在多个分段共享同一文件时抛出 <see cref="ConflictException"/>。</remarks>
    Task<bool> DeleteSegmentAsync(
        Guid roomId, Guid recordingId, Guid segmentId, RecordingAccess access, CancellationToken cancellationToken);

    /// <summary>将指定教室的全部录像分段移入回收站，用于删除教室或导入配置前清理媒体数据。</summary>
    /// <param name="roomIds">教室主键集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>存在进行中的录像、目录中有未登记文件或录像关联教室不存在时抛出 <see cref="ConflictException"/>。</remarks>
    Task TrashRoomsAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken);

    /// <summary>读取回收站保留天数。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>保留天数；未设置时返回系统默认值。</returns>
    Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken);

    /// <summary>设置回收站保留天数。</summary>
    /// <param name="days">保留天数，有效范围 1–3650。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>超出范围抛出 <see cref="ArgumentException"/>。</remarks>
    Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken);

    /// <summary>列出回收站中的录像分段。</summary>
    /// <param name="access">请求用户权限信息，决定条目是否可还原或删除。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按删除时间倒序排列的回收站条目，包含过期时间与权限标志。</returns>
    Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken);

    /// <summary>把回收站分段还原到原录像会话，必要时重建录像记录。</summary>
    /// <param name="id">回收站条目主键。</param>
    /// <param name="access">请求用户权限信息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>无权限时返回 false，还原成功返回 true。</returns>
    /// <remarks>条目不存在或磁盘文件缺失抛出 <see cref="KeyNotFoundException"/>；原教室已删除或原会话状态冲突抛出 <see cref="ConflictException"/>。</remarks>
    Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken);

    /// <summary>打开回收站录像分段的只读下载流。</summary>
    /// <param name="id">回收站条目主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>下载流与文件名。</returns>
    /// <remarks>条目或磁盘文件不存在时抛出 <see cref="KeyNotFoundException"/>。</remarks>
    Task<MediaDownload> OpenTrashDownloadAsync(
        Guid id, CancellationToken cancellationToken);

    /// <summary>永久删除单个回收站条目及其磁盘文件。</summary>
    /// <param name="id">回收站条目主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>若同一文件仍被有效录像或其他回收站条目引用，则只删除条目而保留文件。</remarks>
    Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>清空回收站中的全部条目并删除不再被引用的磁盘文件。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task ClearTrashAsync(CancellationToken cancellationToken);

    /// <summary>清理已超过保留期的回收站条目及其磁盘文件。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>单个条目删除失败时记录日志并保留条目，等待后续定时任务重试。</remarks>
    Task PurgeExpiredTrashAsync(CancellationToken cancellationToken);

    /// <summary>打开指定录像分段的下载流。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="recordingId">录像主键。</param>
    /// <param name="segmentId">分段主键。</param>
    /// <param name="preview">为 true 时经预览服务转封装后返回可快速播放的预览流，否则返回原始文件流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>下载流与文件名。</returns>
    /// <remarks>分段或磁盘文件不存在时抛出 <see cref="KeyNotFoundException"/>。</remarks>
    Task<MediaDownload> OpenDownloadAsync(
        Guid roomId, Guid recordingId, Guid segmentId, bool preview, CancellationToken cancellationToken);

    /// <summary>获取当前存在进行中录像的教室主键列表。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>去重的教室主键列表。</returns>
    Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken);

    /// <summary>获取回收站条目的审计信息。</summary>
    /// <param name="id">回收站条目主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>审计信息；条目不存在时返回 null。</returns>
    Task<TrashAuditInfo?> GetTrashAuditInfoAsync(Guid id, CancellationToken cancellationToken);
}
