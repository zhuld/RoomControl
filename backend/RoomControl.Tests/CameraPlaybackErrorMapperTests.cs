using System.Net;
using RoomControl.Api.Integrations;

namespace RoomControl.Tests;

/// <summary>验证 MediaMTX 英文响应与异常会被转换为中文播放错误。</summary>
public sealed class CameraPlaybackErrorMapperTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{\"status\":\"error\",\"error\":\"authentication error\"}", "camera_auth_failed", "鉴权失败")]
    [InlineData(HttpStatusCode.NotFound, "path not found", "camera_stream_not_found", "未找到摄像头视频流")]
    [InlineData(HttpStatusCode.GatewayTimeout, "connection timed out", "camera_stream_timeout", "响应超时")]
    [InlineData(HttpStatusCode.InternalServerError, "connection refused", "camera_stream_unavailable", "无法从摄像头获取视频流")]
    [InlineData(HttpStatusCode.BadRequest, "invalid sdp", "camera_playback_rejected", "拒绝了播放请求")]
    [InlineData(HttpStatusCode.InternalServerError, "", "camera_playback_failed", "摄像头画面加载失败")]
    public void MediaMtxResponse_MapsToChinese(
        HttpStatusCode status,
        string body,
        string expectedCode,
        string expectedText)
    {
        var mapped = CameraPlaybackErrorMapper.FromMediaMtxResponse(status, body);

        Assert.Equal(expectedCode, mapped.Code);
        Assert.Contains(expectedText, mapped.Message);
        Assert.DoesNotContain("authentication error", mapped.Message);
        Assert.DoesNotContain("connection refused", mapped.Message);
        Assert.True(mapped.Retryable);
    }

    [Fact]
    public void MediaMtxException_MapsTimeoutAndConfigFailures()
    {
        var timeout = CameraPlaybackErrorMapper.FromMediaMtxException(
            new CameraUnavailableException("MediaMTX 控制 API 响应超时。"));
        Assert.Equal("media_timeout", timeout.Code);
        Assert.Contains("响应超时", timeout.Message);

        var config = CameraPlaybackErrorMapper.FromMediaMtxException(
            new CameraUnavailableException("MediaMTX 更新摄像头流配置失败（HTTP 400）。"));
        Assert.Equal("camera_config_failed", config.Code);
        Assert.Contains("配置摄像头流失败", config.Message);

        var unavailable = CameraPlaybackErrorMapper.FromMediaMtxException(
            new CameraUnavailableException("无法连接 MediaMTX 控制 API，请检查服务状态与地址配置。"));
        Assert.Equal("media_unavailable", unavailable.Code);
        Assert.Contains("视频服务暂不可用", unavailable.Message);
    }
}
