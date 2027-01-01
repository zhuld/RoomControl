namespace RoomControl.Api.Models;

/// <summary>教室内接入的一路网络摄像头；一个教室可配置多路摄像头。</summary>
public sealed class RoomCamera
{
    /// <summary>摄像头主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属教室主键。</summary>
    public Guid RoomId { get; set; }
    /// <summary>所属教室导航属性。</summary>
    public Room? Room { get; set; }
    /// <summary>摄像头显示名称，在同一教室内唯一。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>教室内展示排序号。</summary>
    public int SortOrder { get; set; }
    /// <summary>摄像头主机地址（点分十进制 IPv4）。</summary>
    public string Host { get; set; } = string.Empty;
    /// <summary>摄像头 RTSP 端口。</summary>
    public int Port { get; set; } = RoomCameraDefaults.Port;
    /// <summary>摄像头通道号。</summary>
    public int Channel { get; set; } = RoomCameraDefaults.Channel;
    /// <summary>摄像头码流号：1 主码流，2 子码流。</summary>
    public int Stream { get; set; } = RoomCameraDefaults.Stream;
    /// <summary>摄像头登录用户名。</summary>
    public string Username { get; set; } = string.Empty;
    /// <summary>摄像头登录密码（加密保存）。</summary>
    public string Password { get; set; } = string.Empty;
    /// <summary>规范化后的摄像头 RTSP 地址（不含认证信息）。</summary>
    public string RtspUrl { get; set; } = string.Empty;
}
