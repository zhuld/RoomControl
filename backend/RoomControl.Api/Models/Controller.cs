namespace RoomControl.Api.Models;

/// <summary>教室连接的中控设备及其 CIP 网络、在线状态和 Join 映射。</summary>
public sealed class Controller
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RoomId { get; set; }
    public Room Room { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string AdapterType { get; set; } = ControllerDefaults.AdapterType;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = ControllerDefaults.Port;
    public CipFraming Framing { get; set; } = CipFraming.Raw;
    public int Ipid { get; set; } = ControllerDefaults.Ipid;
    public bool Enabled { get; set; } = true;
    // 由后台连接管理器维护；服务启动时统一重置为离线。
    public bool IsOnline { get; set; }
    // 最近一次连接失败的原因，连接成功后清空。
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public ICollection<JoinMapping> JoinMappings { get; set; } = new List<JoinMapping>();
}

/// <summary>当前支持的 CIP 报文封装方式。</summary>
public enum CipFraming
{
    Raw
}
