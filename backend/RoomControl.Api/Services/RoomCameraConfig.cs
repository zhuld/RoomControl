using System.Net;
using System.Net.Sockets;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>教室摄像头参数的统一校验：接口保存与配置导入共用同一套规则，避免两处漂移。</summary>
public static class RoomCameraConfig
{
    /// <summary>
    /// 把校验后的参数写入教室；主机地址留空表示不接入，同时清空其余字段。
    /// </summary>
    /// <param name="room">目标教室。</param>
    /// <param name="host">摄像头主机地址。</param>
    /// <param name="port">摄像头 TCP 端口。</param>
    /// <param name="channel">摄像头通道号。</param>
    /// <param name="stream">码流号（1 主 / 2 子）。</param>
    /// <param name="username">登录用户名。</param>
    /// <param name="password">登录密码，留空表示不修改。</param>
    /// <param name="secretProtector">密码加密器；数据库不保存明文凭据。</param>
    /// <param name="subject">用于错误提示前缀的对象描述。</param>
    public static void Apply(
        Room room,
        string? host,
        int port,
        int channel,
        int stream,
        string? username,
        string? password,
        ICameraSecretProtector secretProtector,
        string subject)
    {
        var trimmedHost = host?.Trim() ?? string.Empty;
        if (trimmedHost.Length == 0)
        {
            Clear(room);
            return;
        }

        if (trimmedHost.Length > Limits.MaxHostLength)
        {
            throw new ArgumentException($"{subject}的摄像头主机地址不能超过 {Limits.MaxHostLength} 个字符。");
        }

        // 防止 SSRF：主机地址只允许合法的主机名或 IP 地址字符，禁止嵌入凭据、路径等 URL 注入片段。
        if (!IsValidCameraHost(trimmedHost))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址格式非法，仅允许主机名或 IP 地址。");
        }

        // 摄像头通常部署在同一局域网，因此允许私有网段（10/8、172.16/12、192.168/16）。
        // 仍拒绝回环、链路本地（含云元数据 169.254.169.254）、多播与未指定地址，
        // 避免把服务端自身或元数据端点当作摄像头。主机名由连接时 DNS 解析，
        // 部署环境应通过网络隔离或防火墙限制服务器出站访问。
        if (IPAddress.TryParse(trimmedHost, out var address) && IsBlockedCameraAddress(address))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址不能指向本机或链路本地地址。");
        }
        if (port is < 1 or > Limits.MaxCameraPort)
        {
            throw new ArgumentException($"{subject}的摄像头端口需在 1–{Limits.MaxCameraPort} 之间。");
        }
        if (channel is < 1 or > Limits.MaxCameraChannel)
        {
            throw new ArgumentException($"{subject}的摄像头通道号需在 1–{Limits.MaxCameraChannel} 之间。");
        }
        if (stream is not (1 or 2))
        {
            throw new ArgumentException($"{subject}的摄像头码流只能是主码流或子码流。");
        }

        var trimmedUsername = username?.Trim() ?? string.Empty;
        if (trimmedUsername.Length > Limits.MaxCameraUsernameLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头用户名不能超过 {Limits.MaxCameraUsernameLength} 个字符。");
        }
        var trimmedPassword = password ?? string.Empty;
        if (trimmedPassword.Length > Limits.MaxCameraPasswordLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头密码不能超过 {Limits.MaxCameraPasswordLength} 个字符。");
        }

        room.CameraHost = trimmedHost;
        room.CameraPort = port;
        room.CameraChannel = channel;
        room.CameraStream = stream;
        room.CameraUsername = trimmedUsername;
        // 密码留空表示沿用已保存的密码：接口不回显密码，界面留空即视为不修改。
        if (trimmedPassword.Length > 0)
        {
            room.CameraPassword = secretProtector.Protect(trimmedPassword);
        }
    }

    /// <summary>清空摄像头配置，恢复为未接入状态。</summary>
    private static void Clear(Room room)
    {
        room.CameraHost = string.Empty;
        room.CameraPort = RoomCameraDefaults.Port;
        room.CameraChannel = RoomCameraDefaults.Channel;
        room.CameraStream = RoomCameraDefaults.Stream;
        room.CameraUsername = string.Empty;
        room.CameraPassword = string.Empty;
    }

    /// <summary>摄像头主机地址只允许主机名或点分十进制 IPv4 地址，禁止嵌入凭据、路径、端口等 URL 注入片段。</summary>
    private static bool IsValidCameraHost(string host)
    {
        if (host.Length == 0)
        {
            return false;
        }

        foreach (var ch in host)
        {
            // 允许字母、数字、点、连字符；IPv4 地址仅用点分十进制，不处理 IPv6 以简化 SSRF 防御。
            if (!char.IsLetterOrDigit(ch) && ch != '.' && ch != '-')
            {
                return false;
            }
        }

        // 不允许纯点或以点/连字符开头结尾，避免形如 ".evil.com" 或 "192.168.1.1." 的歧义地址。
        if (host == "." || host.StartsWith('.') || host.EndsWith('.') ||
            host.StartsWith('-') || host.EndsWith('-'))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 判断 IPv4 是否为回环、链路本地、多播、广播或未指定地址；
    /// 私有网段是局域网摄像头的正常部署位置，予以放行。
    /// </summary>
    private static bool IsBlockedCameraAddress(IPAddress address)
    {
        // 主机格式校验已排除含冒号的 IPv6 写法，这里对其他地址族保守地拒绝。
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        var ipv4 = address.GetAddressBytes();
        return IPAddress.IsLoopback(address)         // 127.0.0.0/8
            || ipv4[0] == 0                          // 0.0.0.0/8 未指定
            || (ipv4[0] == 169 && ipv4[1] == 254)    // 169.254.0.0/16 链路本地（含云元数据）
            || ipv4[0] >= 224;                        // 224.0.0.0/4 多播与广播
    }
}
