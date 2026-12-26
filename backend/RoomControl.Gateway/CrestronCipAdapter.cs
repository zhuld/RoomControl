using System.Net;
using System.Net.Sockets;

namespace RoomControl.Gateway;

/// <summary>通过 TCP CIP Raw 与 Crestron 中控交互，并按完整帧解析 Join 更新。</summary>
public sealed class CrestronCipAdapter : IControllerAdapter
{
    private readonly ControllerEndpoint controller;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolveAddresses;
    private readonly Func<TcpClient, IPAddress[], int, CancellationToken, Task> connect;
    private readonly TcpClient _client = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private NetworkStream? _stream;

    public event Func<AdapterJoinUpdate, Task>? JoinUpdated;
    public event Func<IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    public event Func<AdapterTrafficFrame, Task>? TrafficRecorded;
    private readonly HashSet<int> reportedJoinNumbers = [];
    private readonly Lock reportedLock = new();

    public CrestronCipAdapter(ControllerEndpoint controller)
        : this(controller, Dns.GetHostAddressesAsync, ConnectToAddressesAsync)
    {
    }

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
            var allowedAddresses = addresses.Where(address => !ControllerAddressPolicy.IsBlocked(address)).ToArray();
            if (allowedAddresses.Length == 0)
            {
                throw new ControllerConfigurationException("中控主机未解析到允许的 IPv4 地址。");
            }

            await connect(_client, allowedAddresses, controller.Port, cancellationToken);
            _stream = _client.GetStream();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ControllerConfigurationException))
        {
            throw new IOException($"无法连接中控 {controller.Host}:{controller.Port}。", exception);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        // 只有收到主动连接请求后才发送 Sign On，并等待设备接受该 IPID。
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
                throw new ControllerConfigurationException($"中控拒绝了 IPID {controller.Ipid} 的注册请求。");
            }
        }

        await RequestStateAsync(cancellationToken);
    }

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
                    await WriteCipMessageAsync([0x0E, 0x00, 0x02, 0x00, 0x00], cancellationToken);
                    break;
                case 0x05:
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

    public Task SendAnalogAsync(int joinNumber, ushort value, CancellationToken cancellationToken) =>
        WriteRawAsync(CipProtocolCodec.BuildAnalogCommand(joinNumber, value), cancellationToken);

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

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _writeLock.Dispose();
        await Task.CompletedTask;
    }

    private async Task<CipMessage> ReadNextMessageAsync(CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new InvalidOperationException("CIP 连接尚未建立。");
        // TCP 是字节流，必须先读满固定长度头部，再按头部长度读完负载。
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, cancellationToken);
        if (header[1] != 0)
        {
            throw new InvalidDataException("CIP 报文头无效。");
        }

        var payload = new byte[header[2]];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        var raw = new byte[header.Length + payload.Length];
        header.CopyTo(raw, 0);
        payload.CopyTo(raw, header.Length);
        await RaiseTrafficAsync(new AdapterTrafficFrame(AdapterTrafficDirection.Received, raw));
        return new CipMessage(header[0], payload);
    }

    private async Task WriteCipMessageAsync(byte[] message, CancellationToken cancellationToken)
    {
        await WriteRawAsync(message, cancellationToken);
    }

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
