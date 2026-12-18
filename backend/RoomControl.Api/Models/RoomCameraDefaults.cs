namespace RoomControl.Api.Models;

/// <summary>摄像头的默认连接参数；请求模型与清空配置共用同一来源。</summary>
public static class RoomCameraDefaults
{
    /// <summary>默认 RTSP TCP 端口（554）。</summary>
    public const int Port = 554;
    /// <summary>旧版摄像头配置默认通道号（1）。</summary>
    public const int Channel = 1;
    /// <summary>旧版码流号（1 = 主码流，2 = 子码流）。</summary>
    public const int Stream = 2;
}
