using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.WebUtilities;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>教室摄像头参数的统一校验；接口保存与配置导入共用同一套规则。</summary>
public static class RoomCameraConfig
{
    /// <summary>应用通用 RTSP 配置；地址不含认证信息，凭据单独加密保存。</summary>
    public static void ApplyRtsp(
        Room room,
        string? rtspUrl,
        string? username,
        string? password,
        ICameraSecretProtector secretProtector,
        string subject)
    {
        // trimmedUrl：trimmed Url资源地址。
        var trimmedUrl = rtspUrl?.Trim() ?? string.Empty;
        if (trimmedUrl.Length == 0)
        {
            Clear(room);
            return;
        }

        if (trimmedUrl.Length > Limits.MaxCameraRtspUrlLength ||
            !Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "rtsp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length > 0 ||
            !IsAllowedQuery(uri) ||
            uri.Fragment.Length > 0)
        {
            throw new ArgumentException(
                $"{subject}的摄像头地址必须是有效的 RTSP URL，不能包含账号、密码或片段；仅大华常见地址允许通道和码流查询参数。");
        }

        // host：目标主机名或 IP 地址。
        var host = uri.IdnHost;
        if (host.Length > Limits.MaxHostLength || !IsValidCameraHost(host))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址格式非法，仅允许主机名或 IPv4 地址。");
        }
        if (IPAddress.TryParse(host, out var address) && IsBlockedCameraAddress(address))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址不能指向本机或链路本地地址。");
        }

        // port：目标 TCP/UDP 端口。
        var port = uri.IsDefaultPort ? RoomCameraDefaults.Port : uri.Port;
        if (port is < 1 or > Limits.MaxCameraPort)
        {
            throw new ArgumentException($"{subject}的摄像头 RTSP 端口需在 1–{Limits.MaxCameraPort} 之间。");
        }

        // trimmedUsername：保存trimmed Username值。
        var trimmedUsername = username?.Trim() ?? string.Empty;
        if (trimmedUsername.Length > Limits.MaxCameraUsernameLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头用户名不能超过 {Limits.MaxCameraUsernameLength} 个字符。");
        }

        // trimmedPassword：保存trimmed Password值。
        var trimmedPassword = password ?? string.Empty;
        if (trimmedPassword.Length > Limits.MaxCameraPasswordLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头密码不能超过 {Limits.MaxCameraPasswordLength} 个字符。");
        }

        // path：文件或资源的完整路径。
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        // normalizedUrl：normalized Url资源地址。
        var normalizedUrl = $"rtsp://{host}:{port}/{path}{uri.Query}";
        if (normalizedUrl.Length > Limits.MaxCameraRtspUrlLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头 RTSP 地址不能超过 {Limits.MaxCameraRtspUrlLength} 个字符。");
        }

        room.CameraRtspUrl = normalizedUrl;
        room.CameraHost = host;
        room.CameraPort = port;
        room.CameraChannel = RoomCameraDefaults.Channel;
        room.CameraStream = RoomCameraDefaults.Stream;
        room.CameraUsername = trimmedUsername;
        // 密码留空表示沿用已保存的密码：接口不回显密码，界面留空即视为不修改。
        if (trimmedPassword.Length > 0)
        {
            room.CameraPassword = secretProtector.Protect(trimmedPassword);
        }
    }

    /// <summary>将旧版海康字段转换为常见的 RTSP 通道 URL，供旧配置导入与数据库迁移使用。</summary>
    public static string LegacyRtspUrl(string host, int channel, int stream) =>
        string.IsNullOrWhiteSpace(host)
            ? string.Empty
            : $"rtsp://{host}:{RoomCameraDefaults.Port}/Streaming/Channels/{channel * 100 + stream}";

    /// <summary>兼容旧版配置文档中的海康主机/通道字段。</summary>
    public static void ApplyLegacy(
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
        // trimmedHost：保存主机地址。
        var trimmedHost = host?.Trim() ?? string.Empty;
        if (trimmedHost.Length == 0)
        {
            Clear(room);
            return;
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

        ApplyRtsp(
            room,
            LegacyRtspUrl(trimmedHost, channel, stream),
            username,
            password,
            secretProtector,
            subject);
        // 保留旧配置字段的值，使旧版本导出的配置仍可被新版本往返兼容。
        room.CameraPort = port;
        room.CameraChannel = channel;
        room.CameraStream = stream;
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
        room.CameraRtspUrl = string.Empty;
    }

    /// <summary>判断是否满足Is Allowed Query条件。</summary>
    private static bool IsAllowedQuery(Uri uri)
    {
        if (uri.Query.Length == 0)
        {
            return true;
        }

        if (!string.Equals(uri.AbsolutePath, "/cam/realmonitor", StringComparison.Ordinal))
        {
            return false;
        }

        // query：组合后的查询或筛选条件。
        var query = QueryHelpers.ParseQuery(uri.Query);
        return query.Count == 2 &&
            query.TryGetValue("channel", out var channel) && channel.Count == 1 &&
            int.TryParse(channel[0], NumberStyles.None, CultureInfo.InvariantCulture, out var channelNumber) &&
            channelNumber is >= 1 and <= Limits.MaxCameraChannel &&
            query.TryGetValue("subtype", out var subtype) && subtype.Count == 1 &&
            subtype[0] is "0" or "1";
    }

    /// <summary>主机地址只允许主机名或点分十进制 IPv4 地址，禁止嵌入路径等 URL 片段。</summary>
    private static bool IsValidCameraHost(string host)
    {
        if (host.Length == 0)
        {
            return false;
        }

        // ch：当前循环迭代出的元素。
        foreach (var ch in host)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '.' && ch != '-')
            {
                return false;
            }
        }

        return host != "." && !host.StartsWith('.') && !host.EndsWith('.') &&
            !host.StartsWith('-') && !host.EndsWith('-');
    }

    /// <summary>拒绝回环、链路本地（含云元数据）、多播与未指定地址；允许摄像头常用私有网段。</summary>
    private static bool IsBlockedCameraAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        // ipv4：保存ipv4值。
        var ipv4 = address.GetAddressBytes();
        return IPAddress.IsLoopback(address)
            || ipv4[0] == 0
            || (ipv4[0] == 169 && ipv4[1] == 254)
            || ipv4[0] >= 224;
    }
}
