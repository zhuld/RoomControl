namespace RoomControl.Api.Models;

/// <summary>已删除录像文件的快照；不依赖教室或录像会话继续存在。</summary>
public sealed class TrashedRecordingSegment
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public string RoomName { get; set; } = "";
    public string Building { get; set; } = "";
    public string Floor { get; set; } = "";
    public Guid RecordingId { get; set; }
    public string Actor { get; set; } = "";
    public Guid? OwnerUserId { get; set; }
    public Guid? DeletedByUserId { get; set; }
    public string DirectoryName { get; set; } = "";
    public string StorageRoot { get; set; } = "";
    public CameraRecordingStatus RecordingStatus { get; set; }
    public DateTimeOffset RecordingStartedAtUtc { get; set; }
    public DateTimeOffset? RecordingEndedAtUtc { get; set; }
    public string FileName { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? EndedAtUtc { get; set; }
    public DateTimeOffset DeletedAtUtc { get; set; }
}
