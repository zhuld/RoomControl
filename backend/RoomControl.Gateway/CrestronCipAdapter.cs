using System.Net;
using System.Net.Sockets;

namespace RoomControl.Gateway;

/// <summary>通过 TCP CIP Raw 与 Crestron 中控交互，并按完整帧解析 Join 更新。</summary>
public sealed class CrestronCipAdapter : IControllerAdapter
{
    /// <summary>保存用于controller的类型级状态。</summary>
    private readonly ControllerEndpoint controller;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolveAddresses;
    private readonly Func<TcpClient, IPAddress[], int, CancellationToken, Task> connect;
    /// <summary>保存所属实例的client状态。</summary>
    private readonly TcpClient _client = new();
    /// <summary>保存所属实例的write Lock状态。</summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// <summary>保存所属实例的stream状态。</summary>
    private NetworkStream? _stream;

    public event Func<AdapterJoinUpdate, Task>? JoinUpdated;
    public event Func<IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    public event Func<AdapterTrafficFrame, Task>? TrafficRecorded;
    /// <summary>保存用于reported Join Numbers的类型级状态。</summary>
    private readonly HashSet<int> reportedJoinNumbers = [];
    /// <summary>保存用于reported Lock的类型级状态。</summary>
    private readonly Lock reportedLock = new();

    /// <summary>执行Crestron Cip Adapter的具体处理。</summary>
    public CrestronCipAdapter(ControllerEndpoint controller)
        : this(controller, Dns.GetHostAddressesAsync, ConnectToAddressesAsync)
    {
    }

    /// <summary>执行Crestron Cip Adapter的具体处理。</summary>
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
            // addresses：保存addresses值。
            var addresses = await resolveAddresses(controller.Host, cancellationToken);
            // allowedAddresses：保存allowed Addresses值。
            var allowedAddresses = addresses.Where(address => !ControllerAddressPolicy.IsBlocked(address)).ToArray();
            if (allowedAddresses.Length == 0)
            {
                throw new ControllerConfigurationException("中控主机未解析到允许的 IPv4 地址。");
            }

            await connect(_client, allowedAddresses, controller.Port, cancellationToken);
            _stream = _client.GetStream();
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is not (OperationCanceledException or ControllerConfigurationException))
        {
            throw new IOException($"无法连接中控 {controller.Host}:{controller.Port}。", exception);
        }

        // timeout：等待操作结果的超时期限。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        // 只有收到主动连接请求后才发送 Sign On，并等待设备接受该 IPID。
        var registered = false;
        while (!registered)
        {
            // message：异步操作返回的 协议或日志中构造的消息。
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
                throw new ControllerConfigurationException($"中控拒绝了 IPID {controller.Ipid} 的注册请求。");
            }
        }

        await RequestStateAsync(cancellationToken);
    }

    /// <summary>连接To Addresses。</summary>
    private static async Task ConnectToAddressesAsync(
        TcpClient client, IPAddress[] addresses, int port, CancellationToken cancellationToken) =>
        await client.ConnectAsync(addresses, port, cancellationToken);

    /// <summary>持续读取报文直到连接结束：应答心跳、转发 Join 更新，并在回放结束时上报本次窗口。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // 长连接循环负责心跳应答、Join 更新转发和状态回放结束通知。
        while (!cancellationToken.IsCancellationRequested)
        {
            // message：异步操作返回的 协议或日志中构造的消息。
            var message = await ReadNextMessageAsync(cancellationToken);
            switch (message.Type)
            {
                case 0x0D:
                    await WriteCipMessageAsync([0x0E, 0x00, 0x02, 0x00, 0x00], cancellationToken);
                    break;
                case 0x05:
                    // update：保存update值。
                    var update = CipProtocolCodec.ParseJoinUpdate(message);
                    if (update is not null)
                    {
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
                    else if (CipProtocolCodec.IsUpdateEnded(message))
                    {
                        // reported：保存reported值。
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
                    // serialUpdate：保存serial Update值。
                    var serialUpdate = CipProtocolCodec.ParseJoinUpdate(message);
                    if (serialUpdate is not null && JoinUpdated is { } serialJoinUpdated)
                    {
                        await serialJoinUpdated(serialUpdate);
                    }
                    break;
            }
        }
    }

    /// <summary>向发送 Join 写入按下和释放两帧，形成一次脉冲。</summary>
    public Task SendDigitalPulseAsync(int joinNumber, CancellationToken cancellationToken) =>
        WriteRawAsync(CipProtocolCodec.BuildDigitalPulseCommand(joinNumber), cancellationToken);

    /// <summary>发送Analog并处理远端响应。</summary>
    public Task SendAnalogAsync(int joinNumber, ushort value, CancellationToken cancellationToken) =>
        WriteRawAsync(CipProtocolCodec.BuildAnalogCommand(joinNumber, value), cancellationToken);

    /// <summary>发送Serial并处理远端响应。</summary>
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

    /// <summary>释放Dispose。</summary>
    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _writeLock.Dispose();
        await Task.CompletedTask;
    }

    /// <summary>读取Next Message并返回结果。</summary>
    private async Task<CipMessage> ReadNextMessageAsync(CancellationToken cancellationToken)
    {
        // stream：流式读取或写入的资源。
        var stream = _stream ?? throw new InvalidOperationException("CIP 连接尚未建立。");
        // TCP 是字节流，必须先读满固定长度头部，再按头部长度读完负载。
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, cancellationToken);
        if (header[1] != 0)
        {
            throw new InvalidDataException("CIP 报文头无效。");
        }

        // payload：新创建的 协议或请求中实际传递的负载。
        var payload = new byte[header[2]];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        // raw：保存raw值。
        var raw = new byte[header.Length + payload.Length];
        header.CopyTo(raw, 0);
        payload.CopyTo(raw, header.Length);
        await RaiseTrafficAsync(new AdapterTrafficFrame(AdapterTrafficDirection.Received, raw));
        return new CipMessage(header[0], payload);
    }

    /// <summary>将Cip Message写入目标。</summary>
    private async Task WriteCipMessageAsync(byte[] message, CancellationToken cancellationToken)
    {
        await WriteRawAsync(message, cancellationToken);
    }

    /// <summary>将Raw写入目标。</summary>
    private async Task WriteRawAsync(byte[] data, CancellationToken cancellationToken)
    {
        // stream：流式读取或写入的资源。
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
