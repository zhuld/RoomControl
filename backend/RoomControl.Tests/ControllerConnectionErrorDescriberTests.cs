using System.Net.Sockets;
using RoomControl.Gateway;

namespace RoomControl.Tests;

/// <summary>验证中控连接异常会转换为可执行的中文提示，而不是暴露底层错误码。</summary>
public sealed class ControllerConnectionErrorDescriberTests
{
    [Fact]
    public void WrappedTimedOutSocket_ReturnsFriendlyTimeoutMessage()
    {
        var exception = new IOException(
            "无法连接中控 192.168.1.10:41794。",
            new SocketException((int)SocketError.TimedOut));

        var message = ControllerConnectionErrorDescriber.Describe(exception, out var timedOut);

        Assert.True(timedOut);
        Assert.Contains("中控无响应", message);
        Assert.Contains("检查设备电源与网络", message);
        Assert.DoesNotContain("TimedOut", message);
        Assert.DoesNotContain("192.168.1.10", message);
    }

    [Fact]
    public void WrappedConnectionRefused_ReturnsFriendlyRefusedMessage()
    {
        var exception = new IOException(
            "无法连接中控 192.168.1.10:41794。",
            new SocketException((int)SocketError.ConnectionRefused));

        var message = ControllerConnectionErrorDescriber.Describe(exception, out var timedOut);

        Assert.False(timedOut);
        Assert.Contains("中控拒绝连接", message);
        Assert.Contains("端口", message);
        Assert.DoesNotContain("ConnectionRefused", message);
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, "无法解析中控地址")]
    [InlineData(SocketError.HostUnreachable, "网络不可达")]
    [InlineData(SocketError.ConnectionReset, "中控连接被中断")]
    [InlineData(SocketError.AccessDenied, "防火墙")]
    [InlineData(SocketError.AddressNotAvailable, "中控地址不可用")]
    [InlineData(SocketError.Fault, "无法连接中控")]
    public void SocketErrors_MapToActionableChineseMessages(SocketError error, string expected)
    {
        var message = ControllerConnectionErrorDescriber.Describe(new SocketException((int)error), out _);

        Assert.Contains(expected, message);
        Assert.DoesNotContain(nameof(SocketError), message);
        Assert.DoesNotContain(error.ToString(), message);
    }

    [Fact]
    public void OperationCanceled_IsTreatedAsRegistrationTimeout()
    {
        var message = ControllerConnectionErrorDescriber.Describe(
            new OperationCanceledException(),
            out var timedOut);

        Assert.True(timedOut);
        Assert.Contains("注册阶段未响应", message);
        Assert.Contains("IPID", message);
    }

    [Fact]
    public void InvalidData_ReturnsProtocolHint()
    {
        var message = ControllerConnectionErrorDescriber.Describe(
            new InvalidDataException("CIP 报文头无效。"),
            out var timedOut);

        Assert.False(timedOut);
        Assert.Contains("通讯数据异常", message);
        Assert.Contains("CIP Raw", message);
    }

    [Fact]
    public void PlainIOException_KeepsOwnFriendlyMessage()
    {
        var message = ControllerConnectionErrorDescriber.Describe(
            new IOException("CIP 连接已断开，正在重试。"),
            out var timedOut);

        Assert.False(timedOut);
        Assert.Equal("CIP 连接已断开，正在重试。", message);
    }
}
