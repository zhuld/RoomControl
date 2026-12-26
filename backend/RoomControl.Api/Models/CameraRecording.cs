namespace RoomControl.Api.Models;

/// <summary>表示Camera Recording相关的数据和职责。</summary>
public sealed class CameraRecording
{
    /// <summary>获取或设置Id的当前值。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>获取或设置RoomId的当前值。</summary>
    public Guid RoomId { get; set; }
    /// <summary>获取或设置Room的当前值。</summary>
    public Room? Room { get; set; }
    /// <summary>获取或设置Actor的当前值。</summary>
    public string Actor { get; set; } = string.Empty;
    /// <summary>获取或设置OwnerUserId的当前值。</summary>
    public Guid? OwnerUserId { get; set; }
    /// <summary>获取或设置DirectoryName的当前值。</summary>
    public string DirectoryName { get; set; } = string.Empty;
    /// <summary>获取或设置StorageRoot的当前值。</summary>
    public string? StorageRoot { get; set; }
    /// <summary>获取或设置Status的当前值。</summary>
    public CameraRecordingStatus Status { get; set; } = CameraRecordingStatus.Recording;
    /// <summary>获取或设置StartedAtUtc的当前值。</summary>
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>获取或设置EndedAtUtc的当前值。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }
    /// <summary>获取或设置SizeBytes的当前值。</summary>
    public long SizeBytes { get; set; }
    /// <summary>获取或设置Segments的当前值。</summary>
    public ICollection<CameraRecordingSegment> Segments { get; set; } = [];
}

/// <summary>表示Camera Recording Segment相关的数据和职责。</summary>
public sealed class CameraRecordingSegment
{
    /// <summary>获取或设置Id的当前值。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>获取或设置RecordingId的当前值。</summary>
    public Guid RecordingId { get; set; }
    /// <summary>获取或设置Recording的当前值。</summary>
    public CameraRecording? Recording { get; set; }
    /// <summary>获取或设置FileName的当前值。</summary>
    public string FileName { get; set; } = string.Empty;
    /// <summary>获取或设置SizeBytes的当前值。</summary>
    public long SizeBytes { get; set; }
    /// <summary>获取或设置StartedAtUtc的当前值。</summary>
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>获取或设置EndedAtUtc的当前值。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }
}

/// <summary>表示Camera Recording Status相关的数据和职责。</summary>
public enum CameraRecordingStatus
{
    Recording = 0,
    Completed = 1,
    Failed = 2
}
