using System.Net;
using System.Net.Sockets;

namespace RoomControl.Gateway;

/// <summary>通过 TCP CIP Raw 与 Crestron 中控交互，并按完整帧解析 Join 更新。</summary>
public sealed class CrestronCipAdapter : IControllerAdapter
{
    /// <summary>所属中控的连接配置（地址、端口、IPID 与帧格式）。</summary>
    private readonly ControllerEndpoint controller;
    /// <summary>主机名解析委托，默认使用系统 DNS，可在测试中替换。</summary>
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolveAddresses;
    /// <summary>TCP 连接委托，默认连接允许的地址列表，可在测试中替换。</summary>
    private readonly Func<TcpClient, IPAddress[], int, CancellationToken, Task> connect;
    /// <summary>底层 TCP 客户端，连接建立与释放均通过它完成。</summary>
    private readonly TcpClient _client = new();
    /// <summary>串行化并发写入，避免心跳应答与控制指令的报文交错。</summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// <summary>连接建立后的网络流；未连接时为 <c>null</c>。</summary>
    private NetworkStream? _stream;

    /// <summary>Join 状态上报；按报文读取顺序串行触发处理器。</summary>
    public event Func<AdapterJoinUpdate, Task>? JoinUpdated;
    /// <summary>一次全量状态回放结束；参数为本次回放窗口内上报过的 Join 编号。</summary>
    public event Func<IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    /// <summary>链路层原始收发；仅用于管理员监视通讯。</summary>
    public event Func<AdapterTrafficFrame, Task>? TrafficRecorded;
    /// <summary>本次状态回放窗口内已上报的数字 Join 编号，受 <see cref="reportedLock"/> 保护。</summary>
    private readonly HashSet<int> reportedJoinNumbers = [];
    /// <summary>保护 <see cref="reportedJoinNumbers"/> 的锁，避免读取线程与状态请求重置并发冲突。</summary>
    private readonly Lock reportedLock = new();

    /// <summary>使用真实 DNS 与 TCP 连接创建适配器。</summary>
    public CrestronCipAdapter(ControllerEndpoint controller)
        : this(controller, Dns.GetHostAddressesAsync, ConnectToAddressesAsync)
    {
    }

    /// <summary>注入地址解析与连接委托，供测试替换网络边界。</summary>
    internal CrestronCipAdapter(
        ControllerEndpoint controller,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveAddresses,
        Func<TcpClient, IPAddress[], int, CancellationToken, Task> connect)
    {
        this.controller = controller;
        this.resolveAddresses = resolveAddresses;
        this.connect = connect;
    }

    /// <summary>建立 TCP 连接，完成设备查询/注册握手，并请求首次状态回放。</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (controller.Framing != CipFraming.Raw)
        {
            throw new ControllerConfigurationException("仅支持 CIP Raw 帧格式。");
        }

        try
        {
            var addresses = await resolveAddresses(controller.Host, cancellationToken);
            // 过滤掉受限网段与非 IPv4 地址，防止连接被策略禁止的目标。
            var allowedAddresses = addresses.Where(address => !ControllerAddressPolicy.IsBlocked(address)).ToArray();
            if (allowedAddresses.Length == 0)
            {
                throw new ControllerConfigurationException("中控主机未解析到允许的 IPv4 地址。");
            }

            await connect(_client, allowedAddresses, controller.Port, cancellationToken);
            _stream = _client.GetStream();
        }
        // 取消与配置错误原样抛出，其余连接/解析异常统一包装为 IOException 交由网关重试。
        catch (Exception exception) when (exception is not (OperationCanceledException or ControllerConfigurationException))
        {
            throw new IOException($"无法连接中控 {controller.Host}:{controller.Port}。", exception);
        }

        // 注册阶段共用一个 20 秒截止时间，并随调用方取消令牌联动。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        // 只有收到设备发出的连接查询（0x0F）后才发送 Sign On，并等待设备接受该 IPID。
        var registered = false;
        while (!registered)
        {
            var message = await ReadNextMessageAsync(timeout.Token);
            if (message.Type == 0x0F)
            {
                await WriteCipMessageAsync(CipProtocolCodec.BuildSignOn(controller.Ipid), timeout.Token);
            }
            else if (CipProtocolCodec.IsAccepted(message))
            {
                registered = true;
            }
            else if (CipProtocolCodec.IsRefused(message))
            {
                // IPID 冲突或权限问题重试无法自愈，抛出配置异常交由网关放慢重试。
                throw new ControllerConfigurationException($"中控拒绝了 IPID {controller.Ipid} 的注册请求。");
            }
        }

        await RequestStateAsync(cancellationToken);
    }

    /// <summary>默认的连接实现：按解析出的地址列表依次尝试建立 TCP 连接。</summary>
    private static async Task ConnectToAddressesAsync(
        TcpClient client, IPAddress[] addresses, int port, CancellationToken cancellationToken) =>
        await client.ConnectAsync(addresses, port, cancellationToken);

    /// <summary>持续读取报文直到连接结束：应答心跳、转发 Join 更新，并在回放结束时上报本次窗口。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // 长连接循环负责心跳应答、Join 更新转发和状态回放结束通知。
        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await ReadNextMessageAsync(cancellationToken);
            switch (message.Type)
            {
                case 0x0D:
                    // 心跳请求 0x0D 以固定应答 0x0E 回复，不产生状态或业务事件。
                    await WriteCipMessageAsync([0x0E, 0x00, 0x02, 0x00, 0x00], cancellationToken);
                    break;
                case 0x05:
                    var update = CipProtocolCodec.ParseJoinUpdate(message);
                    if (update is not null)
                    {
                        // 仅数字 Join 参与回放窗口记录，用于结束时补齐未上报的低电平状态。
                        if (update.Kind == AdapterJoinKind.Digital)
                        {
                            lock (reportedLock)
                            {
                                reportedJoinNumbers.Add(update.JoinNumber);
                            }
                        }
                        if (JoinUpdated is { } joinUpdated)
                        {
                            await joinUpdated(update);
                        }
                    }
                    // 回放结束标记是一条不携带 Join 更新的 Join Event，因此只在解析失败时检查。
                    else if (CipProtocolCodec.IsUpdateEnded(message))
                    {
                        // 在锁内完成快照与清空，回调在锁外执行，避免持锁调用外部处理器。
                        int[] reported;
                        lock (reportedLock)
                        {
                            reported = reportedJoinNumbers.ToArray();
                            reportedJoinNumbers.Clear();
                        }
                        if (StateRefreshCompleted is { } refreshCompleted)
                        {
                            await refreshCompleted(reported);
                        }
                    }
                    break;
                case 0x12:
                    // 串口 Join 更新使用独立的 0x12 消息类型，不参与数字回放窗口统计。
                    var serialUpdate = CipProtocolCodec.ParseJoinUpdate(message);
                    if (serialUpdate is not null && JoinUpdated is { } serialJoinUpdated)
                    {
                        await serialJoinUpdated(serialUpdate);
                    }
                    break;
            }
        }
    }

    /// <summary>向指定数字 Join 先后写入按下与释放两帧，形成一次脉冲。</summary>
    public Task SendDigitalPulseAsync(int joinNumber, CancellationToken cancellationToken) =>
        WriteRawAsync(CipProtocolCodec.BuildDigitalPulseCommand(joinNumber), cancellationToken);

    /// <summary>向模拟 Join 写入设定值。</summary>
    public Task SendAnalogAsync(int joinNumber, ushort value, CancellationToken cancellationToken) =>
        WriteRawAsync(CipProtocolCodec.BuildAnalogCommand(joinNumber, value), cancellationToken);

    /// <summary>向串口 Join 写入 ASCII 文本。</summary>
    public Task SendSerialAsync(int joinNumber, string value, CancellationToken cancellationToken) =>
        WriteRawAsync(CipProtocolCodec.BuildSerialCommand(joinNumber, value), cancellationToken);

    /// <summary>开始新一轮全量状态回放，并清空上一轮的上报记录。</summary>
    public Task RequestStateAsync(CancellationToken cancellationToken)
    {
        // 每轮回放单独记录上报过的 Join，结束时用于清除过期高电平快照。
        lock (reportedLock)
        {
            reportedJoinNumbers.Clear();
        }
        return WriteCipMessageAsync(CipProtocolCodec.BuildUpdateRequest(), cancellationToken);
    }

    /// <summary>释放底层 TCP 客户端与写锁。</summary>
    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _writeLock.Dispose();
        await Task.CompletedTask;
    }

    /// <summary>从 TCP 字节流读取一条完整 CIP 报文，并记录接收方向的原始字节。</summary>
    private async Task<CipMessage> ReadNextMessageAsync(CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new InvalidOperationException("CIP 连接尚未建立。");
        // TCP 是字节流，必须先读满固定长度头部，再按头部长度读完负载。
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, cancellationToken);
        // 协议要求保留字节为 0x00，否则说明字节流已错位或对端不是 CIP Raw。
        if (header[1] != 0)
        {
            throw new InvalidDataException("CIP 报文头无效。");
        }

        var payload = new byte[header[2]];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        // 重新拼回头部后记录流量，便于管理员看到完整的线上报文。
        var raw = new byte[header.Length + payload.Length];
        header.CopyTo(raw, 0);
        payload.CopyTo(raw, header.Length);
        await RaiseTrafficAsync(new AdapterTrafficFrame(AdapterTrafficDirection.Received, raw));
        return new CipMessage(header[0], payload);
    }

    /// <summary>发送一条已编码的 CIP 报文（包含完整 3 字节头）。</summary>
    private async Task WriteCipMessageAsync(byte[] message, CancellationToken cancellationToken)
    {
        await WriteRawAsync(message, cancellationToken);
    }

    /// <summary>在写锁保护下写入原始字节、刷新流并记录发送流量。</summary>
    private async Task WriteRawAsync(byte[] data, CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new InvalidOperationException("CIP 连接尚未建立。");
        // 多个调用方可能同时发心跳应答和控制命令，写锁避免报文交错。
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(data, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }

        await RaiseTrafficAsync(new AdapterTrafficFrame(AdapterTrafficDirection.Sent, data));
    }

    /// <summary>转发原始报文；通讯监视失败不能影响协议收发。</summary>
    private async Task RaiseTrafficAsync(AdapterTrafficFrame frame)
    {
        if (TrafficRecorded is not { } handler)
        {
            return;
        }

        try
        {
            await handler(frame);
        }
        catch
        {
            // 监视是诊断能力，任何处理异常都不应中断连接或指令下发。
        }
    }
}
