namespace RoomControl.Api.Models;

/// <summary>教室连接的中控设备及其 CIP 网络、在线状态和 Join 映射。</summary>
public sealed class Controller
{
    /// <summary>中控主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属教室的主键。</summary>
    public Guid RoomId { get; set; }
    /// <summary>所属教室导航属性。</summary>
    public Room Room { get; set; } = null!;
    /// <summary>中控显示名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>中控适配器类型标识。</summary>
    public string AdapterType { get; set; } = ControllerDefaults.AdapterType;
    /// <summary>中控主机地址或 IP。</summary>
    public string Host { get; set; } = string.Empty;
    /// <summary>中控 TCP 端口号。</summary>
    public int Port { get; set; } = ControllerDefaults.Port;
    /// <summary>CIP 报文封装方式。</summary>
    public CipFraming Framing { get; set; } = CipFraming.Raw;
    /// <summary>Crestron IPID。</summary>
    public int Ipid { get; set; } = ControllerDefaults.Ipid;
    /// <summary>是否启用该中控连接。</summary>
    public bool Enabled { get; set; } = true;
    // 由后台连接管理器维护；服务启动时统一重置为离线。
    /// <summary>当前在线状态，由后台连接管理器维护；服务启动时统一重置为离线。</summary>
    public bool IsOnline { get; set; }
    // 最近一次连接失败的原因，连接成功后清空。
    /// <summary>最近一次连接失败的原因，连接成功后清空。</summary>
    public string? LastError { get; set; }
    /// <summary>最后一次状态更新的 UTC 时间。</summary>
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>该中控下的 Join 映射集合。</summary>
    public ICollection<JoinMapping> JoinMappings { get; set; } = new List<JoinMapping>();
}

/// <summary>当前支持的 CIP 报文封装方式。</summary>
public enum CipFraming
{
    /// <summary>原始封装方式。</summary>
    Raw
}
