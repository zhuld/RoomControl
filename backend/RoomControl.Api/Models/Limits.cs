namespace RoomControl.Api.Models;

/// <summary>接口校验与数据库列宽的共享上限，避免同一约束在多处硬编码后漂移。</summary>
public static class Limits
{
    /// <summary>创建楼栋时自动生成楼层数的上限（0 表示不自动生成楼层）。</summary>
    public const int MaxAutoFloors = 100;

    /// <summary>执行记录列表返回的最近条数。</summary>
    public const int RecentExecutionLimit = 100;

    /// <summary>楼栋或楼层名称的最大长度。</summary>
    public const int MaxLocationNameLength = 60;

    /// <summary>教室、控制点、手动任务等通用名称的最大长度。</summary>
    public const int MaxNameLength = 120;

    /// <summary>主机名或 IP 地址字符串的最大长度。</summary>
    public const int MaxHostLength = 255;

    /// <summary>显示名称（DisplayName）的最大长度。</summary>
    public const int MaxDisplayNameLength = 60;

    /// <summary>副标题的最大长度。</summary>
    public const int MaxSubtitleLength = 80;

    /// <summary>Logo Data URL 的最大字符数；对应的原始图片约 200 KB。</summary>
    public const int MaxLogoLength = 300_000;

    /// <summary>Logo 图片文件的最大体积（KB）。</summary>
    public const int MaxLogoImageKilobytes = 200;

    /// <summary>发送/状态/使能 Join 号的最小值。</summary>
    public const int MinJoinNumber = 1;

    /// <summary>发送/状态/使能 Join 号的最大值。</summary>
    public const int MaxJoinNumber = 32768;

    /// <summary>用户名的最大长度。</summary>
    public const int MaxUsernameLength = 60;

    /// <summary>普通用户密码的最小长度。</summary>
    public const int MinPasswordLength = 8;

    /// <summary>管理员密码的最小长度；管理员权限更大，要求更长的口令。</summary>
    public const int MinAdminPasswordLength = 12;

    /// <summary>用户密码的最大长度。</summary>
    public const int MaxPasswordLength = 128;

    /// <summary>时区偏移量的最大值（分钟），840 分钟 = +14:00。</summary>
    public const int MaxTimezoneOffsetMinutes = 840;

    /// <summary>TCP 端口号的最大值。</summary>
    public const int MaxTcpPort = 65535;

    /// <summary>设备/中控 IPID 的最大值。</summary>
    public const int MaxIpid = 254;

    /// <summary>摄像头 TCP 端口号的最大值。</summary>
    public const int MaxCameraPort = 65535;

    /// <summary>摄像头通道号的最大值（ISAPI 通道编号 = 通道号 × 100 + 码流号）。</summary>
    public const int MaxCameraChannel = 99;

    /// <summary>摄像头登录用户名的最大长度。</summary>
    public const int MaxCameraUsernameLength = 120;

    /// <summary>摄像头登录密码的最大长度（明文，用于表单校验）。</summary>
    public const int MaxCameraPasswordLength = 200;

    /// <summary>摄像头密码密文列的最大长度；Data Protection 密文明显长于明文。</summary>
    public const int MaxCameraPasswordCipherLength = 2048;

    /// <summary>摄像头 RTSP 地址的最大长度。</summary>
    public const int MaxCameraRtspUrlLength = 2048;

    /// <summary>单个教室允许接入的最大摄像头数量。</summary>
    public const int MaxRoomCameras = 16;
}
