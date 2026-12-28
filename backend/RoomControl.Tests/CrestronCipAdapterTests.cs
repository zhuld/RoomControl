using System.Net;
using System.Net.Sockets;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;
using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>使用本机 TCP 模拟器验证 CIP Raw 连接握手、命令发送和回报处理。</summary>
public sealed class CrestronCipAdapterTests
{
    /// <summary>执行Raw Session_Registers Sends Commands Without Refreshing Join State的具体处理。</summary>
    [Fact]
    public async Task RawSession_RegistersSendsCommandsWithoutRefreshingJoinState()
    {
        // listener：保存listener值。
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // port：目标 TCP/UDP 端口。
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // timeout：新创建的 等待操作结果的超时期限。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        // serverTask：保存server Task值。
        var serverTask = RunRawSimulatorAsync(listener, timeout.Token);
        // adapter：保存adapter值。
        await using var adapter = new CrestronCipAdapter(CreateController(port));
        // receivedUpdate：保存received Update值。
        var receivedUpdate = new TaskCompletionSource<AdapterJoinUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        // refreshCompleted：保存refresh Completed值。
        var refreshCompleted = new TaskCompletionSource<IReadOnlyCollection<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.JoinUpdated += update =>
        {
            receivedUpdate.TrySetResult(update);
            return Task.CompletedTask;
        };
        adapter.StateRefreshCompleted += reported =>
        {
            refreshCompleted.TrySetResult(reported);
            return Task.CompletedTask;
        };

        await adapter.ConnectAsync(timeout.Token);
        // receiveTask：保存receive Task值。
        var receiveTask = adapter.RunAsync(timeout.Token);
        await adapter.SendDigitalPulseAsync(5, timeout.Token);
        await adapter.SendAnalogAsync(5, 500, timeout.Token);
        await adapter.SendSerialAsync(101, "OK", timeout.Token);

        // update：保存update值。
        var update = await receivedUpdate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new AdapterJoinUpdate(5, true), update);
        // reported：保存reported值。
        var reported = await refreshCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(5, reported);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiveTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serverTask);
    }

    /// <summary>连接Async_Rejects Unsupported Legacy Framing。</summary>
    [Fact]
    public async Task ConnectAsync_RejectsUnsupportedLegacyFraming()
    {
        // adapter：保存adapter值。
        await using var adapter = new CrestronCipAdapter(new ControllerEndpoint(
            Guid.NewGuid(),
            "crestron-cip",
            "127.0.0.1",
            41794,
            3,
            (CipFraming)1));

        // error：异步操作返回的 本次捕获或需报告的错误。
        var error = await Assert.ThrowsAsync<ControllerConfigurationException>(
            () => adapter.ConnectAsync(CancellationToken.None));
        Assert.Contains("仅支持 CIP Raw", error.Message);
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("0.1.2.3")]
    /// <summary>连接Async_Rejects Blocked Resolved Addresses。</summary>
    [InlineData("224.0.0.1")]
    /// <summary>连接Async_Rejects Blocked Resolved Addresses。</summary>
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task ConnectAsync_RejectsBlockedResolvedAddresses(string address)
    {
        // connected：保存布尔控制状态。
        var connected = false;
        // adapter：保存adapter值。
        await using var adapter = new CrestronCipAdapter(
            CreateController(41794) with { Host = "controller.example" },
            (_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }),
            (_, _, _, _) =>
            {
                connected = true;
                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<ControllerConfigurationException>(() => adapter.ConnectAsync(CancellationToken.None));
        Assert.False(connected);
    }

    [Fact]
    public async Task ConnectAsync_LocalhostUsesAllowedIpv4Addresses()
    {
        IPAddress[]? connectedAddresses = null;
        var addresses = new[]
        {
            IPAddress.IPv6Loopback,
            IPAddress.Loopback,
            IPAddress.Parse("127.12.34.56"),
            IPAddress.Parse("192.168.10.20"),
            IPAddress.Parse("169.254.169.254")
        };
        await using var adapter = new CrestronCipAdapter(
            CreateController(41794) with { Host = "localhost" },
            (_, _) => Task.FromResult(addresses),
            (_, resolved, _, _) =>
            {
                connectedAddresses = resolved;
                throw new IOException("test connection stopped");
            });

        await Assert.ThrowsAsync<IOException>(() => adapter.ConnectAsync(CancellationToken.None));
        Assert.Equal(new[] { addresses[1], addresses[2], addresses[3] }, connectedAddresses);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.12.34.56")]
    [InlineData("192.168.10.20")]
    public void ValidateController_AllowsIpv4LoopbackAndPrivateAddresses(string host)
    {
        var adapter = DefinitionValidation.ValidateController("crestron-cip", host, 41794, 3);

        Assert.Equal("crestron-cip", adapter.Key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("169.254.169.254")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    public void ValidateController_RejectsEmptyOrBlockedAddresses(string host)
    {
        Assert.Throws<ArgumentException>(() =>
            DefinitionValidation.ValidateController("crestron-cip", host, 41794, 3));
    }

    [Fact]
    public void ControllerTypes_NewControllerRequiresHost()
    {
        var adapter = ControllerAdapterTypes.Find("crestron-cip");

        Assert.NotNull(adapter);
        Assert.Empty(adapter.DefaultHost);
        Assert.Throws<ArgumentException>(() =>
            DefinitionValidation.ValidateController(adapter.Key, adapter.DefaultHost, adapter.DefaultPort, adapter.DefaultIpid));
    }

    /// <summary>创建Controller。</summary>
    private static ControllerEndpoint CreateController(int port) => new(
        Guid.NewGuid(),
        "crestron-cip",
        "127.0.0.1",
        port,
        3);

    /// <summary>运行Raw Simulator。</summary>
    private static async Task RunRawSimulatorAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        // 模拟器按实际报文顺序完成注册、接收脉冲、状态请求并回报 Join。
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        // stream：流式读取或写入的资源。
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0x0F, 0x00, 0x01, 0x02 }, cancellationToken);

        // signOn：保存sign On值。
        var signOn = await ReadRawMessageAsync(stream, cancellationToken);
        Assert.Equal(0x0A, signOn[0]);
        Assert.Equal(3, signOn[4]);
        await stream.WriteAsync(new byte[] { 0x02, 0x00, 0x04, 0x00, 0x00, 0x00, 0x03 }, cancellationToken);
        Assert.Equal(CipProtocolCodec.BuildUpdateRequest(), await ReadRawMessageAsync(stream, cancellationToken));
        Assert.Equal(new byte[] { 0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x27, 0x04, 0x00 },
            await ReadRawMessageAsync(stream, cancellationToken));
        Assert.Equal(new byte[] { 0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x27, 0x04, 0x80 },
            await ReadRawMessageAsync(stream, cancellationToken));
        Assert.Equal(
            CipProtocolCodec.BuildAnalogCommand(5, 500),
            await ReadRawMessageAsync(stream, cancellationToken));
        Assert.Equal(
            CipProtocolCodec.BuildSerialCommand(101, "OK"),
            await ReadRawMessageAsync(stream, cancellationToken));
        await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00 },
            cancellationToken);
        await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x05, 0x00, 0x00, 0x02, 0x03, 0x16 },
            cancellationToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    /// <summary>读取Raw Message并返回结果。</summary>
    private static async Task<byte[]> ReadRawMessageAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        // header：保存header值。
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, cancellationToken);
        // message：新创建的 协议或日志中构造的消息。
        var message = new byte[header.Length + header[2]];
        header.CopyTo(message, 0);
        await stream.ReadExactlyAsync(message.AsMemory(header.Length), cancellationToken);
        // message：协议或日志中构造的消息。
        return message;
    }

}
