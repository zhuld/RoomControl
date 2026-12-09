namespace RoomControl.Api.Models;

/// <summary>海康摄像头的默认连接参数；请求模型与清空配置共用同一来源。</summary>
public static class RoomCameraDefaults
{
    /// <summary>默认摄像头 TCP 端口（80）。</summary>
    public const int Port = 80;
    /// <summary>默认摄像头 ISAPI 通道号（1）。</summary>
    public const int Channel = 1;
    /// <summary>默认码流号（1 = 主码流，2 = 子码流）。</summary>
    public const int Stream = 2;
}
