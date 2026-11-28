using System.Net;
using System.Net.Sockets;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>教室摄像头参数的统一校验：接口保存与配置导入共用同一套规则，避免两处漂移。</summary>
public static class RoomCameraConfig
{
    /// <summary>
    /// 把校验后的参数写入教室；主机地址留空表示不接入，同时清空其余字段。
    /// <paramref name="subject"/> 用于错误提示前缀（如「教室「A101」」），接口保存时传空串。
    /// </summary>
    public static void Apply(
        Room room,
        string? host,
        int port,
        int channel,
        int stream,
        string? username,
        string? password,
        string subject)
    {
        var trimmedHost = host?.Trim() ?? string.Empty;
        if (trimmedHost.Length == 0)
        {
            Clear(room);
            return;
        }

        if (trimmedHost.Length > 255)
        {
            throw new ArgumentException($"{subject}的摄像头主机地址不能超过 255 个字符。");
        }

        // 防止 SSRF：主机地址只允许合法的主机名或 IP 地址字符，禁止嵌入凭据、路径等 URL 注入片段。
        if (!IsValidCameraHost(trimmedHost))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址格式非法，仅允许主机名或 IP 地址。");
        }

        // 防止 SSRF：直接指定的 IP 地址不能是回环、私有、链路本地或多播地址，
        // 避免服务器被用作跳板访问内网资源或云服务元数据。主机名由连接时 DNS 解析，
        // 部署环境应通过网络隔离或防火墙限制服务器出站访问。
        if (IPAddress.TryParse(trimmedHost, out var address))
        {
            if (IsPrivateOrLoopbackAddress(address))
            {
                throw new ArgumentException($"{subject}的摄像头主机地址不能指向本机或内网地址。");
            }
        }
        if (port is < 1 or > 65535)
        {
            throw new ArgumentException($"{subject}的摄像头端口需在 1–65535 之间。");
        }
        if (channel is < 1 or > 99)
        {
            throw new ArgumentException($"{subject}的摄像头通道号需在 1–99 之间。");
        }
        if (stream is not (1 or 2))
        {
            throw new ArgumentException($"{subject}的摄像头码流只能是主码流或子码流。");
        }

        var trimmedUsername = username?.Trim() ?? string.Empty;
        if (trimmedUsername.Length > 120)
        {
            throw new ArgumentException($"{subject}的摄像头用户名不能超过 120 个字符。");
        }
        var trimmedPassword = password ?? string.Empty;
        if (trimmedPassword.Length > 200)
        {
            throw new ArgumentException($"{subject}的摄像头密码不能超过 200 个字符。");
        }

        room.CameraHost = trimmedHost;
        room.CameraPort = port;
        room.CameraChannel = channel;
        room.CameraStream = stream;
        room.CameraUsername = trimmedUsername;
        // 密码留空表示沿用已保存的密码：接口不回显密码，界面留空即视为不修改。
        if (trimmedPassword.Length > 0)
        {
            room.CameraPassword = trimmedPassword;
        }
    }

    /// <summary>清空摄像头配置，恢复为未接入状态。</summary>
    public static void Clear(Room room)
    {
        room.CameraHost = string.Empty;
        room.CameraPort = 80;
        room.CameraChannel = 1;
        room.CameraStream = 2;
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

    /// <summary>判断 IP 地址是否为回环、私有（RFC 1918）、链路本地或多播地址。</summary>
    private static bool IsPrivateOrLoopbackAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // IPv6：回环 ::1、链路本地 fe80::/10、独占本地 fc00::/7、多播 ff00::/8 等均视为受限。
            var bytes = address.GetAddressBytes();
            if (bytes.Length == 16 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0 &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0 &&
                bytes[12] == 0 && bytes[13] == 0 && bytes[14] == 0 && bytes[15] == 1)
            {
                return true; // ::1
            }
            if (bytes.Length >= 2 && (bytes[0] & 0xFF) == 0xFE && (bytes[1] & 0xC0) == 0x80)
            {
                return true; // fe80::/10 链路本地
            }
            if (bytes.Length >= 1 && (bytes[0] & 0xFE) == 0xFC)
            {
                return true; // fc00::/7 独占本地
            }
            if (bytes.Length >= 1 && (bytes[0] & 0xFF) == 0xFF)
            {
                return true; // ff00::/8 多播
            }
            return false;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true; // 未知地址族，保守地视为受限
        }

        var ipv4 = address.GetAddressBytes();
        // 回环 127.0.0.0/8
        if (ipv4[0] == 127)
        {
            return true;
        }
        // 私有 10.0.0.0/8
        if (ipv4[0] == 10)
        {
            return true;
        }
        // 私有 172.16.0.0/12
        if (ipv4[0] == 172 && ipv4[1] >= 16 && ipv4[1] <= 31)
        {
            return true;
        }
        // 私有 192.168.0.0/16
        if (ipv4[0] == 192 && ipv4[1] == 168)
        {
            return true;
        }
        // 链路本地 169.254.0.0/16（云服务元数据常见地址）
        if (ipv4[0] == 169 && ipv4[1] == 254)
        {
            return true;
        }
        // 多播 224.0.0.0/4
        if (ipv4[0] >= 224 && ipv4[0] <= 239)
        {
            return true;
        }
        // 限制广播 255.255.255.255
        if (ipv4[0] == 255 && ipv4[1] == 255 && ipv4[2] == 255 && ipv4[3] == 255)
        {
            return true;
        }

        return false;
    }
}
