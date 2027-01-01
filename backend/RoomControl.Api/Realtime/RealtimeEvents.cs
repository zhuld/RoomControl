namespace RoomControl.Api.Realtime;

/// <summary>实时事件名常量；前后端与协议文档共用同一组名称。</summary>
public static class RealtimeEvents
{
    /// <summary>数字量 Join 状态变化。</summary>
    public const string JoinStateChanged = "joinStateChanged";

    /// <summary>模拟量或串口 Join 数值变化。</summary>
    public const string JoinValueChanged = "joinValueChanged";

    /// <summary>中控在线状态变化。</summary>
    public const string ControllerStatusChanged = "controllerStatusChanged";

    /// <summary>中控原始通讯记录，仅管理员可订阅。</summary>
    public const string ControllerTraffic = "controllerTraffic";
}
