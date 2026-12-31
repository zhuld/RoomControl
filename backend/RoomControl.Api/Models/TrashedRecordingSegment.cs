namespace RoomControl.Api.Models;

/// <summary>已删除录像文件的快照；不依赖教室或录像会话继续存在。</summary>
public sealed class TrashedRecordingSegment
{
    /// <summary>回收站记录主键。</summary>
    public Guid Id { get; set; }
    /// <summary>原教室主键；教室被删除后仍保留用于追溯。</summary>
    public Guid RoomId { get; set; }
    /// <summary>删除时的教室名称快照。</summary>
    public string RoomName { get; set; } = "";
    /// <summary>删除时的楼栋名称快照。</summary>
    public string Building { get; set; } = "";
    /// <summary>删除时的楼层名称快照。</summary>
    public string Floor { get; set; } = "";
    /// <summary>原所属录像会话主键。</summary>
    public Guid RecordingId { get; set; }
    /// <summary>录像触发者用户名快照。</summary>
    public string Actor { get; set; } = "";
    /// <summary>录像所有者用户主键；历史数据可为空。</summary>
    public Guid? OwnerUserId { get; set; }
    /// <summary>执行删除的用户主键，用于限制非管理员只能恢复自己删除的分段。</summary>
    public Guid? DeletedByUserId { get; set; }
    /// <summary>原录像存储目录名。</summary>
    public string DirectoryName { get; set; } = "";
    /// <summary>原录像存储根目录。</summary>
    public string StorageRoot { get; set; } = "";
    /// <summary>删除时原录像会话的状态。</summary>
    public CameraRecordingStatus RecordingStatus { get; set; }
    /// <summary>原录像会话开始时间（UTC）。</summary>
    public DateTimeOffset RecordingStartedAtUtc { get; set; }
    /// <summary>原录像会话结束时间（UTC），可为空。</summary>
    public DateTimeOffset? RecordingEndedAtUtc { get; set; }
    /// <summary>回收站中的分段文件名。</summary>
    public string FileName { get; set; } = "";
    /// <summary>分段文件字节数。</summary>
    public long SizeBytes { get; set; }
    /// <summary>分段开始时间（UTC）。</summary>
    public DateTimeOffset StartedAtUtc { get; set; }
    /// <summary>分段结束时间（UTC），可为空。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }
    /// <summary>移入回收站的时间（UTC），用于计算保留期到期时间。</summary>
    public DateTimeOffset DeletedAtUtc { get; set; }
}
