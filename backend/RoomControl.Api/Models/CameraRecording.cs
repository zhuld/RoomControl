namespace RoomControl.Api.Models;

public sealed class CameraRecording
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RoomId { get; set; }
    public Room? Room { get; set; }
    public string Actor { get; set; } = string.Empty;
    public Guid? OwnerUserId { get; set; }
    public string DirectoryName { get; set; } = string.Empty;
    public string? StorageRoot { get; set; }
    public CameraRecordingStatus Status { get; set; } = CameraRecordingStatus.Recording;
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAtUtc { get; set; }
    public long SizeBytes { get; set; }
    public ICollection<CameraRecordingSegment> Segments { get; set; } = [];
}

public sealed class CameraRecordingSegment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RecordingId { get; set; }
    public CameraRecording? Recording { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAtUtc { get; set; }
}

public enum CameraRecordingStatus
{
    Recording = 0,
    Completed = 1,
    Failed = 2
}
