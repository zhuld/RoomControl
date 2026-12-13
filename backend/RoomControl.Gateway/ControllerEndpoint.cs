namespace RoomControl.Gateway;

/// <summary>中控连接所需的传输参数；与持久化实体解耦，便于网关独立部署。</summary>
public sealed record ControllerEndpoint(
    Guid Id,
    string AdapterType,
    string Host,
    int Port,
    int Ipid,
    CipFraming Framing = CipFraming.Raw)
{
    /// <summary>连接参数签名；任一参数变化都需要重建连接工作循环。</summary>
    public string Signature => $"{AdapterType}|{Host}|{Port}|{Ipid}|{Framing}";
}

/// <summary>中控报文封装方式；当前仅支持 CIP Raw。</summary>
public enum CipFraming
{
    Raw
}
