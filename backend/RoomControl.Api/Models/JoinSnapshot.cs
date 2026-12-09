namespace RoomControl.Api.Models;

/// <summary>中控最近一次上报的 Join 值及其上报时间；数字状态只有高低两种，未上报时按低电平处理。</summary>
public sealed class JoinSnapshot
{
    /// <summary>所属中控的主键。</summary>
    public Guid ControllerId { get; set; }
    /// <summary>Join 的信号类型。</summary>
    public JoinKind Kind { get; set; }
    /// <summary>Join 号。</summary>
    public int JoinNumber { get; set; }
    /// <summary>数字状态值：true 表示高电平，false 表示低电平。</summary>
    public bool DigitalValue { get; set; }
    // 最近一次收到设备上报的时间，界面据此显示状态新鲜度。
    /// <summary>最近一次收到设备上报的时间，界面据此显示状态新鲜度。</summary>
    public DateTimeOffset LastReportedAtUtc { get; set; }
}
