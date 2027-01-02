using RoomControl.Api.Models;

namespace RoomControl.Api.Contracts;

/// <summary>登录请求的账号与密码。</summary>
/// <param name="Username">登录用户名。</param>
/// <param name="Password">登录密码明文，仅在传输层加密后使用。</param>
public sealed record LoginRequest(string Username, string Password);

/// <summary>更新当前登录用户的界面偏好；内容必须是 JSON 对象且不超过 8 KiB。</summary>
public sealed record UpdateUiPreferencesRequest(System.Text.Json.JsonElement Preferences);

/// <summary>创建教室时提交的名称及所属楼栋和楼层；更新时 Version 用于乐观并发校验。</summary>
public sealed record CreateRoomRequest(string Name, string? Building, string? Floor, int? Version = null);

/// <summary>教室列表中的单路摄像头摘要；非管理员不下发 RTSP 地址与用户名。</summary>
public sealed record RoomCameraResponse(
    Guid Id,
    string Name,
    string CameraRtspUrl,
    string CameraUsername,
    string CameraWebRtcUrl);

/// <summary>配置教室网络摄像头；RTSP 地址留空表示不接入，密码留空表示沿用已保存的密码。</summary>
public sealed record SaveRoomCameraRequest(
    string? RtspUrl,
    string? Username = null,
    string? Password = null,
    string? Name = null);

/// <summary>录像会话中的单个文件分段信息。</summary>
public sealed record CameraRecordingSegmentResponse(
    Guid Id,
    string FileName,
    long SizeBytes,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc);

/// <summary>录像会话及其分段列表。</summary>
public sealed record CameraRecordingResponse(
    Guid Id,
    string Status,
    string Actor,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    long SizeBytes,
    IReadOnlyList<CameraRecordingSegmentResponse> Segments);

/// <summary>教室当前录像状态及可用录像列表。</summary>
public sealed record CameraRecordingStatusResponse(
    bool IsRecording,
    Guid? ActiveRecordingId,
    DateTimeOffset? StartedAtUtc,
    IReadOnlyList<CameraRecordingResponse> Items);

/// <summary>跨教室录像列表项，包含教室信息和当前用户是否可删除。</summary>
public sealed record CameraRecordingListItemResponse(
    Guid RoomId,
    string RoomName,
    string Building,
    string Floor,
    bool CanDelete,
    CameraRecordingResponse Recording);

/// <summary>回收站中的录像文件与预计到期时间。</summary>
public sealed record TrashedRecordingSegmentResponse(
    Guid Id, string RoomName, string Building, string Floor, string FileName,
    long SizeBytes, DateTimeOffset StartedAtUtc, DateTimeOffset DeletedAtUtc,
    DateTimeOffset ExpiresAtUtc, bool CanRestore);

/// <summary>更新录像回收站保留天数。</summary>
public sealed record UpdateRecordingTrashSettingsRequest(int RetentionDays);

/// <summary>录像回收站当前保留天数。</summary>
public sealed record RecordingTrashSettingsResponse(int RetentionDays);

/// <summary>摄像头 PTZ 移动方向；停止时方向保留为当前按下方向。</summary>
public enum CameraPtzDirection
{
    /// <summary>向上移动。</summary>
    Up,
    /// <summary>向下移动。</summary>
    Down,
    /// <summary>向左移动。</summary>
    Left,
    /// <summary>向右移动。</summary>
    Right,
    /// <summary>镜头拉近。</summary>
    ZoomIn,
    /// <summary>镜头拉远。</summary>
    ZoomOut
}

/// <summary>ONVIF PTZ 连续移动或停止请求。</summary>
public sealed record CameraPtzRequest(CameraPtzDirection Direction, bool Moving);

/// <summary>更新站点名称、副标题和可选的 Data URL Logo。</summary>
public sealed record UpdateBrandingRequest(string DisplayName, string Subtitle, string? LogoDataUrl);

/// <summary>创建楼栋，可选地批量创建楼层（沿用站点现有命名）。</summary>
public sealed record CreateBuildingRequest(string Name, int FloorCount = 0);

/// <summary>创建或重命名楼栋/楼层的请求。</summary>
public sealed record LocationNameRequest(string Name);

/// <summary>按给定顺序重排全部楼栋，教室选择和教室列表按此顺序排列楼栋。</summary>
public sealed record ReorderBuildingsRequest(IReadOnlyList<Guid> BuildingIds);

/// <summary>创建中控连接的网络地址和 CIP 标识。</summary>
public sealed record CreateControllerRequest(
    string AdapterType,
    string Host,
    int Port,
    int Ipid);

/// <summary>更新中控连接配置，并允许启用或停用该连接。</summary>
public sealed record UpdateControllerRequest(
    string AdapterType,
    string Host,
    int Port,
    int Ipid,
    bool Enabled);

/// <summary>创建或更新 Join 映射；使能 Join 可不配置，不配置时默认开启操作前确认。</summary>
public sealed record JoinMappingDefinitionRequest(
    string Name,
    int SendJoinNumber,
    int StateJoinNumber,
    int? EnableJoinNumber,
    bool ShowConfirmationPopup = true,
    int? Version = null,
    JoinKind? Kind = null);

/// <summary>设置模拟 Join 的 16 位无符号值。</summary>
public sealed record SetAnalogJoinRequest(ushort Value);

/// <summary>设置串口 Join 的 ASCII 文本。</summary>
public sealed record SetSerialJoinRequest(string Value);

/// <summary>按给定顺序重排某中控下的全部控制点。</summary>
public sealed record ReorderJoinMappingsRequest(IReadOnlyList<Guid> MappingIds);

/// <summary>把控制点复制到一组目标中控；单点复制与整组复制共用。</summary>
public sealed record CopyJoinMappingsRequest(IReadOnlyList<Guid> ControllerIds);

/// <summary>创建或修改按服务器本地时间执行的一次性或每周重复任务；一个任务可覆盖多间教室的同名控制点。</summary>
public sealed record ScheduleDefinitionRequest(
    IReadOnlyList<Guid> JoinMappingIds,
    string Name,
    ScheduleKind Kind,
    DateTime? RunAtLocal,
    int WeekdayMask,
    TimeSpan LocalTime);

/// <summary>创建或修改手动任务；一个任务聚合多间教室的同名控制点，并显示为总览按钮。</summary>
public sealed record ManualTaskDefinitionRequest(
    IReadOnlyList<Guid> JoinMappingIds,
    string Name,
    bool ConfirmBeforeRun = true,
    int? Version = null);

/// <summary>按给定顺序重排全部手动任务，系统总览按钮按此顺序渲染。</summary>
public sealed record ReorderManualTasksRequest(IReadOnlyList<Guid> TaskIds);

/// <summary>创建用户时提交的身份凭据、角色和启用状态。</summary>
public sealed record CreateUserRequest(string Username, string Password, string Role, bool IsActive);

/// <summary>更新用户时，null 字段表示不修改对应属性；空密码也不会重置密码。</summary>
public sealed record UpdateUserRequest(string? Password, string? Role, bool? IsActive);

/// <summary>修改当前用户密码时提交的旧密码和新密码。</summary>
public sealed record ChangePasswordRequest(string OldPassword, string NewPassword);

/// <summary>修改操作日志的自动清理保留天数；0 表示永久保留。</summary>
public sealed record UpdateLogSettingsRequest(int RetentionDays);

/// <summary>控制点状态反馈；未上报的数字状态按低电平返回。</summary>
public sealed record JoinStateSnapshotResponse(
    bool DigitalValue,
    DateTimeOffset? LastReportedAtUtc,
    ushort? AnalogValue = null,
    string? SerialValue = null);

/// <summary>一条操作日志；Action 已翻译为界面可读文案。</summary>
public sealed record AuditLogEntryResponse(
    Guid Id,
    string Category,
    string Action,
    string Target,
    string Actor,
    int StatusCode,
    DateTimeOffset OccurredAtUtc);

/// <summary>分页后的操作日志；Total 是筛选区间的总条数，不受分页影响。</summary>
public sealed record AuditLogPageResponse(
    IReadOnlyList<AuditLogEntryResponse> Items,
    int Total,
    int Limit,
    int Offset);

/// <summary>单个日志分类在筛选区间内的条数。</summary>
public sealed record AuditLogCategoryCountResponse(string Category, int Count);

/// <summary>日志分类计数；Total 为不套用分类筛选时的总条数。</summary>
public sealed record AuditLogCountsResponse(
    int Total,
    IReadOnlyList<AuditLogCategoryCountResponse> Categories);

/// <summary>系统各服务模块的运行状态与版本；供设置页状态子页面展示。</summary>
public sealed record SystemStatusResponse(
    SystemApiStatus Api,
    SystemDatabaseStatus Database,
    SystemDatabaseStatus MediaDatabase,
    SystemServiceStatus Media,
    SystemServiceStatus ControllerGateway,
    SystemServiceStatus Realtime,
    SystemServiceStatus Scheduler,
    SystemMediaMtxStatus MediaMtx,
    SystemControllerStatus Controllers);

/// <summary>API 进程自身的版本、运行时长与日志目录。</summary>
public sealed record SystemApiStatus(
    string Version,
    long UptimeSeconds,
    string LogDirectory);

/// <summary>SQLite 数据库（核心库或媒体库）连通性与文件所在磁盘空间。</summary>
public sealed record SystemDatabaseStatus(
    string Status,
    long? SizeBytes,
    long? FreeDiskBytes);

/// <summary>独立或进程内服务模块的状态、模式与版本。</summary>
public sealed record SystemServiceStatus(
    string Mode,
    string Status,
    string? Version,
    long? UptimeSeconds,
    string? Detail);

/// <summary>MediaMTX 控制接口的可用性、版本与是否由本服务托管。</summary>
public sealed record SystemMediaMtxStatus(
    string Status,
    string? Version,
    bool Managed);

/// <summary>中控在线数量；数据库不可用时为 null。</summary>
public sealed record SystemControllerStatus(
    int? Online,
    int? Total);

/// <summary>控制状态页模块的启停或重启操作；Action 支持 start、stop、restart。</summary>
public sealed record SystemModuleControlRequest(string? Action);

/// <summary>模块控制结果；Pending 为 true 表示服务即将中断，需要稍后重新读取状态。</summary>
public sealed record SystemModuleControlResponse(
    string Module,
    string Action,
    string Message,
    bool Pending);
