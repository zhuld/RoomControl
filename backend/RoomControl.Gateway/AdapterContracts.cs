using System.Text.Json.Serialization;

namespace RoomControl.Gateway;

/// <summary>Join 信号类型。</summary>
public enum AdapterJoinKind
{
    /// <summary>数字 Join，值为高/低电平。</summary>
    Digital = 0,
    /// <summary>模拟 Join，值为 0–65535。</summary>
    Analog = 1,
    /// <summary>串口 Join，值为 ASCII 文本。</summary>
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
    /// <summary>构造一次数字 Join 状态更新。</summary>
    public AdapterJoinUpdate(int joinNumber, bool value)
        : this(joinNumber, AdapterJoinKind.Digital, value, null, null)
    {
    }

    /// <summary>构造一次模拟 Join 状态更新。</summary>
    public static AdapterJoinUpdate Analog(int joinNumber, ushort value) =>
        new(joinNumber, AdapterJoinKind.Analog, null, value, null);

    /// <summary>构造一次串口 Join 状态更新。</summary>
    public static AdapterJoinUpdate Serial(int joinNumber, string value) =>
        new(joinNumber, AdapterJoinKind.Serial, null, null, value);
}

/// <summary>中控链路上一条原始报文的方向。</summary>
public enum AdapterTrafficDirection
{
    /// <summary>从控制器接收到的字节。</summary>
    Received,
    /// <summary>向控制器发送的字节。</summary>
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

    /// <summary>建立底层连接并完成协议握手；成功后调用方可开始运行读取循环。</summary>
    Task ConnectAsync(CancellationToken cancellationToken);
    /// <summary>持续读取并处理协议报文，直到连接断开或取消；正常返回前应视为断线。</summary>
    Task RunAsync(CancellationToken cancellationToken);
    /// <summary>对指定数字 Join 发送一次按下再释放的脉冲。</summary>
    Task SendDigitalPulseAsync(int joinNumber, CancellationToken cancellationToken);
    /// <summary>向指定模拟 Join 设置数值。</summary>
    Task SendAnalogAsync(int joinNumber, ushort value, CancellationToken cancellationToken);
    /// <summary>向指定串口 Join 发送 ASCII 文本。</summary>
    Task SendSerialAsync(int joinNumber, string value, CancellationToken cancellationToken);
    /// <summary>请求控制器重新回放全部 Join 状态。</summary>
    Task RequestStateAsync(CancellationToken cancellationToken);
}

/// <summary>根据持久化控制器配置创建对应品牌的协议适配器。</summary>
public interface IControllerAdapterFactory
{
    /// <summary>为给定连接配置创建尚未连接的协议适配器。</summary>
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
