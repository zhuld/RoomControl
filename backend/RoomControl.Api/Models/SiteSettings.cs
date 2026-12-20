namespace RoomControl.Api.Models;

/// <summary>站点单例设置；未保存时由默认名称、副标题和日志保留天数提供初始值。</summary>
public sealed class SiteSettings
{
    /// <summary>单例记录的固定主键。</summary>
    public static readonly Guid SingletonId = new("2f6d6a2e-1c2b-4c3f-9d38-6b1f0a5e7c41");
    /// <summary>默认站点显示名称。</summary>
    public const string DefaultDisplayName = "RoomControl";
    /// <summary>默认站点副标题。</summary>
    public const string DefaultSubtitle = "教室中控平台";
    /// <summary>默认保留最近 60 天的操作日志。</summary>
    public const int DefaultLogRetentionDays = 60;
    /// <summary>已删除录像文件默认保留七天。</summary>
    public const int DefaultRecordingTrashRetentionDays = 7;

    /// <summary>站点主键，固定为单例 ID。</summary>
    public Guid Id { get; set; } = SingletonId;
    /// <summary>站点显示名称。</summary>
    public string DisplayName { get; set; } = DefaultDisplayName;
    /// <summary>站点副标题。</summary>
    public string Subtitle { get; set; } = DefaultSubtitle;
    /// <summary>Logo Data URL，可为空。</summary>
    public string? LogoDataUrl { get; set; }
    /// <summary>自动清理超过该天数的操作日志；0 表示永久保留。</summary>
    public int LogRetentionDays { get; set; } = DefaultLogRetentionDays;
    /// <summary>录像回收站保留天数。</summary>
    public int RecordingTrashRetentionDays { get; set; } = DefaultRecordingTrashRetentionDays;
    /// <summary>保留旧版站点设置数据库列；录像目录已不再由站点设置管理。</summary>
    public string? RecordingRoot { get; set; }
}
