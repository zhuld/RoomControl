using System.Net.Sockets;

namespace RoomControl.Gateway;

/// <summary>
/// 将中控连接阶段的底层异常转换为面向运维人员的中文原因，
/// 仅保留可执行的排查方向；原始异常仍由网关日志完整记录。
/// </summary>
internal static class ControllerConnectionErrorDescriber
{
    /// <summary>描述连接失败原因，并标记是否属于超时类故障。</summary>
    public static string Describe(Exception exception, out bool timedOut)
    {
        var socket = FindSocketException(exception);
        timedOut = socket?.SocketErrorCode == SocketError.TimedOut || exception is OperationCanceledException;

        if (socket is not null)
        {
            return DescribeSocketError(socket.SocketErrorCode);
        }

        // 注册阶段等待设备连接查询超时，通常与协议或 IPID 配置有关。
        if (exception is OperationCanceledException)
        {
            return "中控在注册阶段未响应，请确认设备为 CIP Raw 协议并核对 IPID 配置。";
        }

        if (exception is InvalidDataException)
        {
            return "中控通讯数据异常，请确认设备为 CIP Raw 协议并核对 IPID 与端口配置。";
        }

        // 适配器主动抛出的中文断线提示可直接展示；其余系统异常不暴露英文原文。
        if (exception is IOException && exception.InnerException is null)
        {
            return exception.Message;
        }

        return "无法连接中控，请检查设备电源、网络及地址、端口配置。";
    }

    /// <summary>沿内部异常链查找底层 Socket 异常。</summary>
    private static SocketException? FindSocketException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket)
            {
                return socket;
            }
        }

        return null;
    }

    /// <summary>按常见 Socket 错误码给出可执行的排查建议。</summary>
    private static string DescribeSocketError(SocketError error) => error switch
    {
        SocketError.TimedOut =>
            "中控无响应，请检查设备电源与网络，或核对中控地址和端口。",
        SocketError.ConnectionRefused =>
            "中控拒绝连接，请确认设备已开机且服务端口可访问，并核对地址与端口配置。",
        SocketError.HostNotFound or SocketError.NoData =>
            "无法解析中控地址，请检查主机名或 IP 地址配置。",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown =>
            "网络不可达，请检查中控与服务器之间的网络连接和路由。",
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NetworkReset =>
            "中控连接被中断，请检查网络稳定性与设备运行状态。",
        SocketError.AccessDenied =>
            "网络连接被拒绝，请检查防火墙或安全软件设置。",
        SocketError.AddressNotAvailable =>
            "中控地址不可用，请核对主机地址配置。",
        _ => "无法连接中控，请检查设备电源、网络及地址、端口配置。",
    };
}
