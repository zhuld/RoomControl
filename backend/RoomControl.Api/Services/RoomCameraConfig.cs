using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.WebUtilities;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>教室摄像头参数的统一校验；接口保存与配置导入共用同一套规则。</summary>
public static class RoomCameraConfig
{
    /// <summary>应用通用 RTSP 配置到教室下的一路摄像头；地址不含认证信息，凭据单独加密保存。</summary>
    /// <param name="camera">要更新配置的摄像头实体。</param>
    /// <param name="rtspUrl">RTSP 地址；为空表示清空该摄像头配置。</param>
    /// <param name="username">摄像头登录用户名。</param>
    /// <param name="password">摄像头登录密码；为空表示沿用已保存的加密密码。</param>
    /// <param name="secretProtector">摄像头密码加密保护器。</param>
    /// <param name="subject">错误消息中的对象名称（如教室名）。</param>
    /// <exception cref="ArgumentException">地址、主机、端口或凭据字段不合法时抛出。</exception>
    public static void ApplyRtsp(
        RoomCamera camera,
        string? rtspUrl,
        string? username,
        string? password,
        ICameraSecretProtector secretProtector,
        string subject)
    {
        var normalized = NormalizeRtsp(rtspUrl, subject);
        if (normalized is null)
        {
            Clear(camera);
            return;
        }

        var (host, port, normalizedUrl) = normalized.Value;
        var trimmedUsername = NormalizeUsername(username, subject);
        var protectedPassword = ProtectPassword(password, secretProtector, subject);

        camera.Host = host;
        camera.Port = port;
        camera.Channel = RoomCameraDefaults.Channel;
        camera.Stream = RoomCameraDefaults.Stream;
        camera.RtspUrl = normalizedUrl;
        camera.Username = trimmedUsername;
        // 密码留空表示沿用已保存的密码：接口不回显密码，界面留空即视为不修改。
        if (protectedPassword is not null)
        {
            camera.Password = protectedPassword;
        }
    }

    /// <summary>旧接口兼容重载：将 RTSP 配置写入教室实体的传统摄像头字段。</summary>
    public static void ApplyRtsp(
        Room room,
        string? rtspUrl,
        string? username,
        string? password,
        ICameraSecretProtector secretProtector,
        string subject)
    {
        var normalized = NormalizeRtsp(rtspUrl, subject);
        if (normalized is null)
        {
            Clear(room);
            return;
        }

        var (host, port, normalizedUrl) = normalized.Value;
        var trimmedUsername = NormalizeUsername(username, subject);
        var protectedPassword = ProtectPassword(password, secretProtector, subject);
        room.CameraHost = host;
        room.CameraPort = port;
        room.CameraChannel = RoomCameraDefaults.Channel;
        room.CameraStream = RoomCameraDefaults.Stream;
        room.CameraRtspUrl = normalizedUrl;
        room.CameraUsername = trimmedUsername;
        if (protectedPassword is not null)
        {
            room.CameraPassword = protectedPassword;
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

    /// <summary>兼容旧版配置文档中的海康主机/通道字段，并写入摄像头实体。</summary>
    public static void ApplyLegacy(
        RoomCamera camera,
        string? host,
        int port,
        int channel,
        int stream,
        string? username,
        string? password,
        ICameraSecretProtector secretProtector,
        string subject)
    {
        var normalizedUrl = NormalizeLegacy(host, port, channel, stream, subject);
        if (normalizedUrl is null)
        {
            Clear(camera);
            return;
        }

        ApplyRtsp(camera, normalizedUrl, username, password, secretProtector, subject);
        // 保留旧配置字段的值，使旧版本导出的配置仍可被新版本往返兼容。
        camera.Port = port;
        camera.Channel = channel;
        camera.Stream = stream;
    }

    /// <summary>旧接口兼容重载：兼容旧版海康主机/通道字段并写入教室实体。</summary>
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
        var normalizedUrl = NormalizeLegacy(host, port, channel, stream, subject);
        if (normalizedUrl is null)
        {
            Clear(room);
            return;
        }

        ApplyRtsp(room, normalizedUrl, username, password, secretProtector, subject);
        room.CameraPort = port;
        room.CameraChannel = channel;
        room.CameraStream = stream;
    }

    /// <summary>把一路摄像头的传统字段镜像到教室旧字段，保持旧版接口与导出兼容。</summary>
    /// <param name="room">目标教室实体。</param>
    /// <param name="camera">作为主摄像头的配置；为 null 时清空旧字段。</param>
    public static void MirrorToLegacy(Room room, RoomCamera? camera)
    {
        if (camera is null)
        {
            Clear(room);
            return;
        }

        room.CameraHost = camera.Host;
        room.CameraPort = camera.Port;
        room.CameraChannel = camera.Channel;
        room.CameraStream = camera.Stream;
        room.CameraUsername = camera.Username;
        room.CameraPassword = camera.Password;
        room.CameraRtspUrl = camera.RtspUrl;
    }

    /// <summary>规范化并校验摄像头名称；同一教室内名称不能为空。</summary>
    public static string NormalizeName(string? name, string subject)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new ArgumentException($"{subject}的摄像头名称不能为空。");
        }
        if (trimmed.Length > Limits.MaxNameLength)
        {
            throw new ArgumentException($"{subject}的摄像头名称不能超过 {Limits.MaxNameLength} 个字符。");
        }
        return trimmed;
    }

    private static (string Host, int Port, string Url)? NormalizeRtsp(string? rtspUrl, string subject)
    {
        // 空地址表示删除摄像头配置并恢复到未接入状态。
        var trimmedUrl = rtspUrl?.Trim() ?? string.Empty;
        if (trimmedUrl.Length == 0)
        {
            return null;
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

        // 主机只允许点分十进制 IPv4，拒绝主机名（避免 MediaMTX 自行解析时 DNS 重绑定到回环或链路本地）及危险地址。
        var host = uri.IdnHost;
        if (host.Length > Limits.MaxHostLength || !IsValidCameraHost(host, out var address))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址格式非法，仅允许有效的 IPv4 地址。");
        }
        if (CameraNetworkPolicy.IsBlocked(address))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址不能指向本机或链路本地地址。");
        }

        // 未显式指定端口时使用默认 RTSP 端口 554。
        var port = uri.IsDefaultPort ? RoomCameraDefaults.Port : uri.Port;
        if (port is < 1 or > Limits.MaxCameraPort)
        {
            throw new ArgumentException($"{subject}的摄像头 RTSP 端口需在 1–{Limits.MaxCameraPort} 之间。");
        }

        // 提取转义后的路径并按固定格式重建规范 URL，去除账号信息与默认端口歧义。
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var normalizedUrl = $"rtsp://{host}:{port}/{path}{uri.Query}";
        if (normalizedUrl.Length > Limits.MaxCameraRtspUrlLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头 RTSP 地址不能超过 {Limits.MaxCameraRtspUrlLength} 个字符。");
        }
        return (host, port, normalizedUrl);
    }

    private static string NormalizeUsername(string? username, string subject)
    {
        var trimmedUsername = username?.Trim() ?? string.Empty;
        if (trimmedUsername.Length > Limits.MaxCameraUsernameLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头用户名不能超过 {Limits.MaxCameraUsernameLength} 个字符。");
        }
        return trimmedUsername;
    }

    private static string? ProtectPassword(string? password, ICameraSecretProtector secretProtector, string subject)
    {
        var trimmedPassword = password ?? string.Empty;
        if (trimmedPassword.Length > Limits.MaxCameraPasswordLength)
        {
            throw new ArgumentException(
                $"{subject}的摄像头密码不能超过 {Limits.MaxCameraPasswordLength} 个字符。");
        }
        // 密码为空表示不修改已保存密文，非空时校验长度后加密保存。
        return trimmedPassword.Length > 0 ? secretProtector.Protect(trimmedPassword) : null;
    }

    private static string? NormalizeLegacy(string? host, int port, int channel, int stream, string subject)
    {
        var trimmedHost = host?.Trim() ?? string.Empty;
        if (trimmedHost.Length == 0)
        {
            return null;
        }
        // 旧版字段同样只接受点分十进制 IPv4，拒绝主机名借 MediaMTX 解析绕过地址策略。
        if (trimmedHost.Length > Limits.MaxHostLength ||
            !IsValidCameraHost(trimmedHost, out var legacyAddress))
        {
            throw new ArgumentException($"{subject}的摄像头主机地址格式非法，仅允许有效的 IPv4 地址。");
        }
        if (CameraNetworkPolicy.IsBlocked(legacyAddress))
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
        return LegacyRtspUrl(trimmedHost, channel, stream);
    }

    /// <summary>清空摄像头的全部连接字段，恢复为未接入状态。</summary>
    private static void Clear(RoomCamera camera)
    {
        camera.Host = string.Empty;
        camera.Port = RoomCameraDefaults.Port;
        camera.Channel = RoomCameraDefaults.Channel;
        camera.Stream = RoomCameraDefaults.Stream;
        camera.Username = string.Empty;
        camera.Password = string.Empty;
        camera.RtspUrl = string.Empty;
    }

    /// <summary>清空教室实体的传统摄像头字段，恢复为未接入状态。</summary>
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

    /// <summary>主机地址只允许点分十进制 IPv4 地址，禁止主机名、路径或其他 URL 片段。</summary>
    private static bool IsValidCameraHost(string host, out IPAddress address)
    {
        address = IPAddress.None;
        if (host.Length == 0)
        {
            return false;
        }

        var parts = host.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }
        foreach (var part in parts)
        {
            // 每段必须是 0–255 的十进制数字，且不允许前导零（避免不同解析器对八进制/十六进制产生歧义）。
            if (part.Length is 0 or > 3 ||
                (part.Length > 1 && part[0] == '0') ||
                !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value is < 0 or > 255)
            {
                return false;
            }
        }

        if (!IPAddress.TryParse(host, out var parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        address = parsed;
        return true;
    }
}
