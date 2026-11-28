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
}
