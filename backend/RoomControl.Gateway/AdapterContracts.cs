using System.Text.Json.Serialization;

namespace RoomControl.Gateway;

/// <summary>Join 信号类型。</summary>
public enum AdapterJoinKind
{
    Digital = 0,
    Analog = 1,
    Serial = 2
}

/// <summary>适配器收到的一次 Join 状态上报。</summary>
[method: JsonConstructor]
public sealed record AdapterJoinUpdate(
    int JoinNumber,
    AdapterJoinKind Kind,
    bool? DigitalValue,
    ushort? AnalogValue,
    string? SerialValue)
{
    /// <summary>执行Adapter Join Update的具体处理。</summary>
    public AdapterJoinUpdate(int joinNumber, bool value)
        : this(joinNumber, AdapterJoinKind.Digital, value, null, null)
    {
    }

    /// <summary>执行Analog的具体处理。</summary>
    public static AdapterJoinUpdate Analog(int joinNumber, ushort value) =>
        new(joinNumber, AdapterJoinKind.Analog, null, value, null);

    /// <summary>执行Serial的具体处理。</summary>
    public static AdapterJoinUpdate Serial(int joinNumber, string value) =>
        new(joinNumber, AdapterJoinKind.Serial, null, null, value);
}

/// <summary>中控链路上一条原始报文的方向。</summary>
public enum AdapterTrafficDirection
{
    Received,
    Sent,
}

/// <summary>适配器在读写链路上捕获到的原始字节，用于管理员实时监视通讯。</summary>
public sealed record AdapterTrafficFrame(AdapterTrafficDirection Direction, byte[] Data);

/// <summary>控制器传输适配器的连接、状态接收与 Join 控制抽象。</summary>
public interface IControllerAdapter : IAsyncDisposable
{
    /// <summary>Join 上报；处理器按报文顺序串行执行，用于保证状态回放与上报的先后关系。</summary>
    event Func<AdapterJoinUpdate, Task>? JoinUpdated;

    /// <summary>
    /// 一次状态回放结束（收到 Update 结束标记）时触发，参数为本次回放窗口内上报过的 Join 编号。
    /// 未出现在其中的 Join 按协议约定为低电平。
    /// </summary>
    event Func<IReadOnlyCollection<int>, Task>? StateRefreshCompleted;

    /// <summary>链路层原始收发；仅用于管理员监视通讯，处理器应保持轻量，不参与协议状态。</summary>
    event Func<AdapterTrafficFrame, Task>? TrafficRecorded;

    Task ConnectAsync(CancellationToken cancellationToken);
    Task RunAsync(CancellationToken cancellationToken);
    Task SendDigitalPulseAsync(int joinNumber, CancellationToken cancellationToken);
    Task SendAnalogAsync(int joinNumber, ushort value, CancellationToken cancellationToken);
    Task SendSerialAsync(int joinNumber, string value, CancellationToken cancellationToken);
    Task RequestStateAsync(CancellationToken cancellationToken);
}

/// <summary>根据持久化控制器配置创建对应品牌的协议适配器。</summary>
public interface IControllerAdapterFactory
{
    IControllerAdapter Create(ControllerEndpoint controller);
}

/// <summary>当前适配器注册表；新增控制器协议时在此分派其实现。</summary>
public sealed class ControllerAdapterFactory : IControllerAdapterFactory
{
    /// <summary>按适配器键分派；未知类型显式失败，避免连接以错误协议启动。</summary>
    public IControllerAdapter Create(ControllerEndpoint controller) =>
        controller.AdapterType switch
        {
            "crestron-cip" => new CrestronCipAdapter(controller),
            _ => throw new ControllerConfigurationException(
                $"不支持的中控适配器「{controller.AdapterType}」。")
        };
}
