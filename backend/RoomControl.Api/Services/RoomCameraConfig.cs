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
    /// <param name="room">要更新摄像头字段的教室实体。</param>
    /// <param name="rtspUrl">RTSP 地址；为空表示清空摄像头配置。</param>
    /// <param name="username">摄像头登录用户名。</param>
    /// <param name="password">摄像头登录密码；为空表示沿用已保存的加密密码。</param>
    /// <param name="secretProtector">摄像头密码加密保护器。</param>
    /// <param name="subject">错误消息中的对象名称（如教室名）。</param>
    /// <exception cref="ArgumentException">地址、主机、端口或凭据字段不合法时抛出。</exception>
    public static void ApplyRtsp(
        Room room,
        string? rtspUrl,
        string? username,
        string? password,
        ICameraSecretProtector secretProtector,
        string subject)
    {
        // 空地址表示移除摄像头配置并恢复到未接入状态。
        var trimmedUrl = rtspUrl?.Trim() ?? string.Empty;
        if (trimmedUrl.Length == 0)
        {
            Clear(room);
            return;
        }

        // 禁止内嵌账号密码与片段；仅放行大华 /cam/realmonitor 的 channel/subtype 查询参数。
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

        // 主机必须为合法主机名或点分十进制 IPv4，拒绝回环、链路本地等危险地址。
        var host = uri.IdnHost;
        if (host.Length > Limits.MaxHostLength || !IsValidCameraHost(host))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址格式非法，仅允许主机名或 IPv4 地址。");
        }
        if (IPAddress.TryParse(host, out var address) && IsBlockedCameraAddress(address))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址不能指向本机或链路本地地址。");
        }

        // 未显式指定端口时使用默认 RTSP 端口 554。
        var port = uri.IsDefaultPort ? RoomCameraDefaults.Port : uri.Port;
        if (port is < 1 or > Limits.MaxCameraPort)
        {
            throw new ArgumentException($"{subject}的摄像头 RTSP 端口需在 1–{Limits.MaxCameraPort} 之间。");
        }

        // 用户名可为空，超长时拒绝。
        var trimmedUsername = username?.Trim() ?? string.Empty;
        if (trimmedUsername.Length > Limits.MaxCameraUsernameLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头用户名不能超过 {Limits.MaxCameraUsernameLength} 个字符。");
        }

        // 密码为空表示不修改已保存密文，非空时校验长度后加密保存。
        var trimmedPassword = password ?? string.Empty;
        if (trimmedPassword.Length > Limits.MaxCameraPasswordLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头密码不能超过 {Limits.MaxCameraPasswordLength} 个字符。");
        }

        // 提取转义后的路径并按固定格式重建规范 URL，去除账号信息与默认端口歧义。
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        // 规范化地址不含认证信息，可安全展示、保存或导出。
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
    /// <param name="host">摄像头主机名或 IP。</param>
    /// <param name="channel">通道号（1–99）。</param>
    /// <param name="stream">码流号：1 主码流，2 子码流。</param>
    /// <returns>海康通道 RTSP 地址；主机为空时返回空字符串。</returns>
    public static string LegacyRtspUrl(string host, int channel, int stream) =>
        string.IsNullOrWhiteSpace(host)
            ? string.Empty
            : $"rtsp://{host}:{RoomCameraDefaults.Port}/Streaming/Channels/{channel * 100 + stream}";

    /// <summary>兼容旧版配置文档中的海康主机/通道字段。</summary>
    /// <param name="room">要更新摄像头字段的教室实体。</param>
    /// <param name="host">旧版海康摄像头主机；为空表示清空配置。</param>
    /// <param name="port">旧版端口，校验后保留以兼容往返导入导出。</param>
    /// <param name="channel">通道号（1–99）。</param>
    /// <param name="stream">码流号：1 主码流，2 子码流。</param>
    /// <param name="username">摄像头用户名。</param>
    /// <param name="password">摄像头密码；为空表示沿用已保存密码。</param>
    /// <param name="secretProtector">摄像头密码加密保护器。</param>
    /// <param name="subject">错误消息中的对象名称。</param>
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
        // 主机为空时清空摄像头配置。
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

        // 复用通用 RTSP 校验与密码加密规则。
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

    /// <summary>仅允许大华 /cam/realmonitor 查询串携带 channel（1–99）与 subtype（0/1）两个参数。</summary>
    /// <param name="uri">待校验的 RTSP 地址。</param>
    /// <returns>查询串为空或恰好为合法大华参数时返回 true。</returns>
    private static bool IsAllowedQuery(Uri uri)
    {
        // 无查询参数直接允许。
        if (uri.Query.Length == 0)
        {
            return true;
        }

        // 只有大华常见取流路径才允许查询参数，避免任意参数进入设备地址。
        if (!string.Equals(uri.AbsolutePath, "/cam/realmonitor", StringComparison.Ordinal))
        {
            return false;
        }

        // 必须且仅包含合法的 channel 与 subtype 各一个值。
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

        // 仅允许字母数字、点与连字符，阻止路径、端口或凭据注入。
        foreach (var ch in host)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '.' && ch != '-')
            {
                return false;
            }
        }

        // 拒绝空标签、前导/尾随点或连字符形式的非法主机名。
        return host != "." && !host.StartsWith('.') && !host.EndsWith('.') &&
            !host.StartsWith('-') && !host.EndsWith('-');
    }

    /// <summary>拒绝回环、链路本地（含云元数据）、多播与未指定地址；允许摄像头常用私有网段。</summary>
    private static bool IsBlockedCameraAddress(IPAddress address)
    {
        // 仅处理 IPv4；IPv6 与其他地址族一律拒绝。
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        // 拒绝回环、0.0.0.0/8、169.254/16 链路本地及 224+ 多播/保留地址；允许常见私有网段。
        var ipv4 = address.GetAddressBytes();
        return IPAddress.IsLoopback(address)
            || ipv4[0] == 0
            || (ipv4[0] == 169 && ipv4[1] == 254)
            || ipv4[0] >= 224;
    }
}
