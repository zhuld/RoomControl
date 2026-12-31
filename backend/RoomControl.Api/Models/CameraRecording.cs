namespace RoomControl.Api.Models;

/// <summary>一次摄像头录像会话，记录所属教室、操作者、存储位置、状态与分段。</summary>
public sealed class CameraRecording
{
    /// <summary>录像会话主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属教室的主键。</summary>
    public Guid RoomId { get; set; }
    /// <summary>所属教室导航属性；媒体库中不映射该关系。</summary>
    public Room? Room { get; set; }
    /// <summary>触发录像的操作者用户名。</summary>
    public string Actor { get; set; } = string.Empty;
    /// <summary>录像所有者用户主键，用于判断删除权限；历史数据可为空。</summary>
    public Guid? OwnerUserId { get; set; }
    /// <summary>录像存储目录名，相对于存储根目录。</summary>
    public string DirectoryName { get; set; } = string.Empty;
    /// <summary>录像存储根目录；为空时按兼容规则回退到旧版根目录。</summary>
    public string? StorageRoot { get; set; }
    /// <summary>录像当前状态。</summary>
    public CameraRecordingStatus Status { get; set; } = CameraRecordingStatus.Recording;
    /// <summary>录像开始时间（UTC）。</summary>
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>录像结束时间（UTC）；仍在录制时为空。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }
    /// <summary>录像会话所有分段的总字节数。</summary>
    public long SizeBytes { get; set; }
    /// <summary>该录像切分出的文件分段集合。</summary>
    public ICollection<CameraRecordingSegment> Segments { get; set; } = [];
}

/// <summary>录像会话切分出的单个媒体文件分段。</summary>
public sealed class CameraRecordingSegment
{
    /// <summary>分段主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属录像会话的主键。</summary>
    public Guid RecordingId { get; set; }
    /// <summary>所属录像会话导航属性。</summary>
    public CameraRecording? Recording { get; set; }
    /// <summary>分段文件名（不含目录）。</summary>
    public string FileName { get; set; } = string.Empty;
    /// <summary>分段文件字节数。</summary>
    public long SizeBytes { get; set; }
    /// <summary>分段开始时间（UTC）。</summary>
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>分段结束时间（UTC）；仍写入时为空。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }
}

/// <summary>录像会话的生命周期状态。</summary>
public enum CameraRecordingStatus
{
    /// <summary>正在录制。</summary>
    Recording = 0,
    /// <summary>已正常完成。</summary>
    Completed = 1,
    /// <summary>录制失败或被异常终止。</summary>
    Failed = 2
}
