namespace RoomControl.Api.Models;

/// <summary>已删除录像文件的快照；不依赖教室或录像会话继续存在。</summary>
public sealed class TrashedRecordingSegment
{
    /// <summary>获取或设置Id的当前值。</summary>
    public Guid Id { get; set; }
    /// <summary>获取或设置RoomId的当前值。</summary>
    public Guid RoomId { get; set; }
    /// <summary>获取或设置RoomName的当前值。</summary>
    public string RoomName { get; set; } = "";
    /// <summary>获取或设置Building的当前值。</summary>
    public string Building { get; set; } = "";
    /// <summary>获取或设置Floor的当前值。</summary>
    public string Floor { get; set; } = "";
    /// <summary>获取或设置RecordingId的当前值。</summary>
    public Guid RecordingId { get; set; }
    /// <summary>获取或设置Actor的当前值。</summary>
    public string Actor { get; set; } = "";
    /// <summary>获取或设置OwnerUserId的当前值。</summary>
    public Guid? OwnerUserId { get; set; }
    /// <summary>获取或设置DeletedByUserId的当前值。</summary>
    public Guid? DeletedByUserId { get; set; }
    /// <summary>获取或设置DirectoryName的当前值。</summary>
    public string DirectoryName { get; set; } = "";
    /// <summary>获取或设置StorageRoot的当前值。</summary>
    public string StorageRoot { get; set; } = "";
    /// <summary>获取或设置RecordingStatus的当前值。</summary>
    public CameraRecordingStatus RecordingStatus { get; set; }
    /// <summary>获取或设置RecordingStartedAtUtc的当前值。</summary>
    public DateTimeOffset RecordingStartedAtUtc { get; set; }
    /// <summary>获取或设置RecordingEndedAtUtc的当前值。</summary>
    public DateTimeOffset? RecordingEndedAtUtc { get; set; }
    /// <summary>获取或设置FileName的当前值。</summary>
    public string FileName { get; set; } = "";
    /// <summary>获取或设置SizeBytes的当前值。</summary>
    public long SizeBytes { get; set; }
    /// <summary>获取或设置StartedAtUtc的当前值。</summary>
    public DateTimeOffset StartedAtUtc { get; set; }
    /// <summary>获取或设置EndedAtUtc的当前值。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }
    /// <summary>获取或设置DeletedAtUtc的当前值。</summary>
    public DateTimeOffset DeletedAtUtc { get; set; }
}
