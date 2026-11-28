namespace RoomControl.Api.Models;

/// <summary>可独立配置楼栋楼层、一个中控连接和一个网络摄像头的房间。</summary>
public sealed class Room
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    // 楼栋与楼层保存名称快照，重命名时由接口同步更新所属教室。
    public string Building { get; set; } = string.Empty;
    public string Floor { get; set; } = string.Empty;
    public Controller? Controller { get; set; }

    // 网络摄像头（海康威视 ISAPI）：主机地址为空表示未接入，其余字段仅在接入后生效。
    public string CameraHost { get; set; } = string.Empty;
    public int CameraPort { get; set; } = 80;
    public int CameraChannel { get; set; } = 1;
    // 1 = 主码流，2 = 子码流；与通道号拼成 ISAPI 通道编号（如 101 / 102），子码流更适合网页预览。
    public int CameraStream { get; set; } = 2;
    public string CameraUsername { get; set; } = string.Empty;
    public string CameraPassword { get; set; } = string.Empty;
}
