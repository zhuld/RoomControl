namespace RoomControl.Api.Models;

/// <summary>默认中控连接参数；模型初值、适配器清单与前端新建表单共用同一来源。</summary>
public static class ControllerDefaults
{
    public const string AdapterType = "crestron-cip";
    public const string Host = "127.0.0.1";
    public const int Port = 41794;
    public const int Ipid = 3;
}
