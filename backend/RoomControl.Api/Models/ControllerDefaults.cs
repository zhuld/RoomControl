namespace RoomControl.Api.Models;

/// <summary>默认中控连接参数；模型初值、适配器清单与前端新建表单共用同一来源。</summary>
public static class ControllerDefaults
{
    /// <summary>默认中控适配器类型标识。</summary>
    public const string AdapterType = "crestron-cip";
    /// <summary>默认中控主机地址。</summary>
    public const string Host = "127.0.0.1";
    /// <summary>默认 CIP 端口号。</summary>
    public const int Port = 41794;
    /// <summary>默认 Crestron IPID。</summary>
    public const int Ipid = 3;
}
