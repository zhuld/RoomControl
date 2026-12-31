using System.Net;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Integrations;

/// <summary>
/// 将 MediaMTX 的英文错误响应、控制 API 不可用异常统一转换为中文播放错误。
/// 原始状态码与响应体由调用方写入日志，不直接返回给浏览器。
/// </summary>
internal static class CameraPlaybackErrorMapper
{
    /// <summary>将 MediaMTX WHEP 非成功响应映射为中文错误。</summary>
    public static CameraPlaybackErrorResponse FromMediaMtxResponse(HttpStatusCode statusCode, string? responseBody)
    {
        var body = (responseBody ?? string.Empty).ToLowerInvariant();
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            ContainsAny(body, "authentication error", "authentication failed", "unauthorized", "forbidden", "access denied"))
        {
            return new CameraPlaybackErrorResponse(
                "camera_auth_failed",
                "视频播放鉴权失败，请刷新页面后重试；若仍失败，请核对摄像头账号和密码配置。",
                true);
        }

        if (statusCode == HttpStatusCode.NotFound || ContainsAny(body, "not found", "path not found", "no such path"))
        {
            return new CameraPlaybackErrorResponse(
                "camera_stream_not_found",
                "未找到摄像头视频流，请确认摄像头已开机并检查教室的摄像头配置。",
                true);
        }

        if (statusCode == HttpStatusCode.RequestTimeout || statusCode == HttpStatusCode.GatewayTimeout ||
            ContainsAny(body, "timeout", "timed out", "deadline exceeded"))
        {
            return new CameraPlaybackErrorResponse(
                "camera_stream_timeout",
                "摄像头视频流响应超时，请检查摄像头网络与设备状态后重试。",
                true);
        }

        if (ContainsAny(body, "connection refused", "no route", "network is unreachable", "source is not available",
                "stream not available", "not available", "not ready", "source error"))
        {
            return new CameraPlaybackErrorResponse(
                "camera_stream_unavailable",
                "无法从摄像头获取视频流，请检查摄像头电源、网络和 RTSP 地址配置。",
                true);
        }

        if (statusCode == HttpStatusCode.BadRequest || statusCode == HttpStatusCode.UnsupportedMediaType ||
            ContainsAny(body, "invalid", "bad request", "unsupported"))
        {
            return new CameraPlaybackErrorResponse(
                "camera_playback_rejected",
                "视频服务拒绝了播放请求，请重新连接；若持续失败请联系管理员检查视频服务。",
                true);
        }

        return new CameraPlaybackErrorResponse(
            "camera_playback_failed",
            "摄像头画面加载失败，请稍后重试；若持续失败请联系管理员检查视频服务。",
            true);
    }

    /// <summary>将控制 API 调用异常映射为中文错误。</summary>
    public static CameraPlaybackErrorResponse FromMediaMtxException(CameraUnavailableException error)
    {
        if (error.Message.Contains("超时", StringComparison.Ordinal))
        {
            return new CameraPlaybackErrorResponse(
                "media_timeout",
                "视频服务响应超时，请稍后重试；若持续失败请联系管理员检查 MediaMTX 服务。",
                true);
        }

        if (error.Message.Contains("配置失败", StringComparison.Ordinal))
        {
            return new CameraPlaybackErrorResponse(
                "camera_config_failed",
                "视频服务配置摄像头流失败，请检查摄像头 RTSP 地址与视频服务状态后重试。",
                true);
        }

        return new CameraPlaybackErrorResponse(
            "media_unavailable",
            "视频服务暂不可用，请联系管理员检查 MediaMTX 服务状态。",
            true);
    }

    /// <summary>浏览器提交的 SDP offer 无效时的中文错误。</summary>
    public static CameraPlaybackErrorResponse InvalidOffer() => new(
        "invalid_offer",
        "摄像头播放请求无效，请重新连接。",
        true);

    /// <summary>MediaMTX 成功响应但缺少有效 SDP 应答或会话地址时的中文错误。</summary>
    public static CameraPlaybackErrorResponse InvalidMediaMtxResponse() => new(
        "invalid_whep_response",
        "视频服务返回了无效的播放响应，请稍后重试。",
        true);

    private static bool ContainsAny(string value, params string[] keywords) =>
        keywords.Any(keyword => value.Contains(keyword, StringComparison.Ordinal));
}
