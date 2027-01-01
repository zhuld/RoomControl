namespace RoomControl.Api.Services;

/// <summary>核心 API 发往独立媒体宿主的内部命令信封；由 Operation 区分操作，其余字段按操作按需填充。</summary>
/// <param name="Operation">操作名称，如 list、start、delete-recording、recording-file-info 等。</param>
/// <param name="RoomId">目标教室主键。</param>
/// <param name="RecordingId">目标录像主键。</param>
/// <param name="SegmentId">目标录像分段主键。</param>
/// <param name="UserId">请求所属用户主键，用于归属权限判断。</param>
/// <param name="RoomIds">批量教室主键，用于教室废弃等批量操作。</param>
/// <param name="Actor">执行操作的用户名，写入录像与审计记录。</param>
/// <param name="Building">录像列表筛选的楼栋名称。</param>
/// <param name="Floor">录像列表筛选的楼层名称。</param>
/// <param name="StartUtc">录像列表筛选的开始时间（UTC）。</param>
/// <param name="EndUtc">录像列表筛选的结束时间（UTC）。</param>
/// <param name="IsAdmin">请求用户是否为管理员，决定是否可操作他人录像。</param>
/// <param name="OnlyIfEmpty">删除录像时是否仅在录像没有分段且目录无未登记文件时允许删除。</param>
/// <param name="Days">回收站保留天数，用于保留期设置操作。</param>
/// <param name="RelayToken">录像中转读取令牌，随 start 命令交给媒体宿主写入 MediaMTX 源地址。</param>
/// <param name="CameraId">录制源摄像头主键；为空时使用教室传统摄像头配置。</param>
public sealed record MediaHostCommand(
    string Operation,
    Guid? RoomId = null,
    Guid? RecordingId = null,
    Guid? SegmentId = null,
    Guid? UserId = null,
    Guid[]? RoomIds = null,
    string? Actor = null,
    string? Building = null,
    string? Floor = null,
    DateTimeOffset? StartUtc = null,
    DateTimeOffset? EndUtc = null,
    bool IsAdmin = false,
    bool OnlyIfEmpty = false,
    int? Days = null,
    string? RelayToken = null,
    Guid? CameraId = null);

/// <summary>内部媒体接口返回的错误响应体。</summary>
/// <param name="Message">可展示给调用方的错误信息。</param>
public sealed record MediaHostError(string Message);

/// <summary>媒体文件元信息，用于打开下载或预览流前由宿主返回文件大小与响应文件名。</summary>
/// <param name="FileName">响应下载时使用的文件名。</param>
/// <param name="Length">文件总字节数。</param>
public sealed record MediaHostFileInfo(string FileName, long Length);

/// <summary>独立媒体宿主向核心 API 批量查询教室目录的请求。</summary>
/// <param name="RoomIds">要查询的教室主键集合。</param>
/// <param name="IncludeCameraCredentials">是否返回摄像头连接参数与解密后的密码；仅允许单教室查询。</param>
public sealed record MediaCatalogRequest(Guid[] RoomIds, bool IncludeCameraCredentials);
