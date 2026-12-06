namespace RoomControl.Api.Models;

/// <summary>接口校验与数据库列宽的共享上限，避免同一约束在多处硬编码后漂移。</summary>
public static class Limits
{
    /// <summary>创建楼栋时自动生成楼层数的上限。</summary>
    public const int MaxAutoFloors = 100;

    /// <summary>执行记录列表返回的最近条数。</summary>
    public const int RecentExecutionLimit = 100;

    public const int MaxLocationNameLength = 60;
    public const int MaxNameLength = 120;
    public const int MaxHostLength = 255;
    public const int MaxDisplayNameLength = 60;
    public const int MaxSubtitleLength = 80;
    /// <summary>Data URL 字符上限；对应的原始图片约 200 KB。</summary>
    public const int MaxLogoLength = 300_000;
    public const int MaxLogoImageKilobytes = 200;

    public const int MinJoinNumber = 1;
    public const int MaxJoinNumber = 32768;

    public const int MaxUsernameLength = 60;
    public const int MinPasswordLength = 6;
    public const int MaxPasswordLength = 128;

    public const int MaxTimezoneOffsetMinutes = 840;
    public const int MaxTcpPort = 65535;
    public const int MaxIpid = 255;

    public const int MaxCameraPort = 65535;
    public const int MaxCameraChannel = 99;
    public const int MaxCameraUsernameLength = 120;
    public const int MaxCameraPasswordLength = 200;
}
