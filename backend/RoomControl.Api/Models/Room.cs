namespace RoomControl.Api.Models;

/// <summary>可独立配置楼栋楼层、一个中控连接和一个网络摄像头的房间。</summary>
public sealed class Room
{
    /// <summary>房间主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>教室名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>楼栋名称快照，重命名时由接口同步更新所属教室。</summary>
    public string Building { get; set; } = string.Empty;
    /// <summary>楼层名称快照，重命名时由接口同步更新所属教室。</summary>
    public string Floor { get; set; } = string.Empty;
    /// <summary>乐观并发版本；每次配置变更递增，客户端提交旧版本时返回 409。</summary>
    public int Version { get; set; }
    /// <summary>关联的中控设备。</summary>
    public Controller? Controller { get; set; }
    /// <summary>教室内接入的多路网络摄像头。</summary>
    public ICollection<RoomCamera> Cameras { get; set; } = [];

    // 通用 RTSP 摄像头；旧字段保留用于迁移既有海康配置和旧版配置文件。
    /// <summary>摄像头主机地址，为空表示未接入。</summary>
    public string CameraHost { get; set; } = string.Empty;
    /// <summary>摄像头 TCP 端口。</summary>
    public int CameraPort { get; set; } = RoomCameraDefaults.Port;
    /// <summary>摄像头 ISAPI 通道号。</summary>
    public int CameraChannel { get; set; } = 1;
    /// <summary>摄像头码流号：1 为主码流，2 为子码流；与通道号拼成 ISAPI 通道编号（如 101 / 102），默认子码流更适合网页预览。</summary>
    public int CameraStream { get; set; } = 2;
    /// <summary>摄像头登录用户名。</summary>
    public string CameraUsername { get; set; } = string.Empty;
    /// <summary>摄像头登录密码。</summary>
    public string CameraPassword { get; set; } = string.Empty;
    /// <summary>摄像头 RTSP 地址（不含认证信息）。</summary>
    public string CameraRtspUrl { get; set; } = string.Empty;
}
