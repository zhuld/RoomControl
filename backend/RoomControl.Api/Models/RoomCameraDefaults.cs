namespace RoomControl.Api.Models;

/// <summary>海康摄像头的默认连接参数；请求模型与清空配置共用同一来源。</summary>
public static class RoomCameraDefaults
{
    public const int Port = 80;
    public const int Channel = 1;
    public const int Stream = 2;
}
