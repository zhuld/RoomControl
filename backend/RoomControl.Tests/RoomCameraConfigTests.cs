using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证通用 RTSP 地址校验、摄像头密钥保护与旧版配置兼容。</summary>
public sealed class RoomCameraConfigTests
{
    [Theory]
    [InlineData("rtsp://192.168.1.64:554/stream")]
    [InlineData("rtsp://10.0.0.10:8554/live/main")]
    [InlineData("rtsp://172.16.5.4:554/live")]
    [InlineData("rtsp://192.168.1.100:554/cam/realmonitor")]
    /// <summary>应用Rtsp_Allows Lan Cameras并更新当前状态。</summary>
    [InlineData("rtsp://192.168.1.64:554/cam/realmonitor?channel=2&subtype=1")]
    /// <summary>应用Rtsp_Allows Lan Cameras并更新当前状态。</summary>
    [InlineData("rtsp://192.168.1.64:554/cam/realmonitor?subtype=0&channel=1")]
    public void ApplyRtsp_AllowsLanCameras(string rtspUrl)
    {
        // room：新创建的 当前关联的教室。
        var room = new Room();

        RoomCameraConfig.ApplyRtsp(room, rtspUrl, "admin", "pwd", TestSecrets.Protector, string.Empty);

        Assert.Equal(rtspUrl, room.CameraRtspUrl);
        Assert.Equal("admin", room.CameraUsername);
        Assert.DoesNotContain("pwd", room.CameraRtspUrl);
        Assert.NotEqual("pwd", room.CameraPassword);
        Assert.Equal("pwd", TestSecrets.Protector.Unprotect(room.CameraPassword));
    }

    [Theory]
    [InlineData("rtsp://127.0.0.1:554/stream")]
    [InlineData("rtsp://169.254.169.254:554/stream")]
    [InlineData("rtsp://0.0.0.0:554/stream")]
    [InlineData("rtsp://224.0.0.1:554/stream")]
    [InlineData("rtsp://[::1]:554/stream")]
    [InlineData("rtsp://camera.example.com:554/stream")]
    [InlineData("rtsp://localhost:554/stream")]
    [InlineData("http://192.168.1.64/stream")]
    [InlineData("rtsp://admin:pwd@192.168.1.64/stream")]
    [InlineData("rtsp://192.168.1.64/stream?password=pwd")]
    [InlineData("rtsp://192.168.1.64/cam/realmonitor?channel=1&subtype=0&password=pwd")]
    [InlineData("rtsp://192.168.1.64/cam/realmonitor?channel=1&channel=2&subtype=0")]
    [InlineData("rtsp://192.168.1.64/cam/realmonitor?channel=0&subtype=0")]
    [InlineData("rtsp://192.168.1.64/cam/realmonitor?channel=100&subtype=0")]
    [InlineData("rtsp://192.168.1.64/cam/realmonitor?channel=1&subtype=2")]
    /// <summary>应用Rtsp_Rejects Unsupported Or Unsafe Addresses并更新当前状态。</summary>
    [InlineData("rtsp://192.168.1.64/cam/realmonitor?channel=1&subtype=0&subtype=1")]
    /// <summary>应用Rtsp_Rejects Unsupported Or Unsafe Addresses并更新当前状态。</summary>
    [InlineData("rtsp://192.168.1.64/other?channel=1&subtype=0")]
    public void ApplyRtsp_RejectsUnsupportedOrUnsafeAddresses(string rtspUrl)
    {
        // room：新创建的 当前关联的教室。
        var room = new Room();

        Assert.Throws<ArgumentException>(() =>
            RoomCameraConfig.ApplyRtsp(room, rtspUrl, "admin", "pwd", TestSecrets.Protector, string.Empty));
    }

    /// <summary>应用Rtsp_Empty Url Clears Config并更新当前状态。</summary>
    [Fact]
    public void ApplyRtsp_EmptyUrlClearsConfig()
    {
        // room：新创建的 当前关联的教室。
        var room = new Room
        {
            CameraHost = "192.168.1.64",
            CameraRtspUrl = "rtsp://192.168.1.64:554/stream",
            CameraUsername = "admin",
            CameraPassword = "pwd"
        };

        RoomCameraConfig.ApplyRtsp(room, "  ", null, null, TestSecrets.Protector, string.Empty);

        Assert.Equal(string.Empty, room.CameraHost);
        Assert.Equal(string.Empty, room.CameraRtspUrl);
        Assert.Equal(string.Empty, room.CameraUsername);
        Assert.Equal(string.Empty, room.CameraPassword);
    }

    /// <summary>应用Legacy_Converts Hikvision Channel To Rtsp Url并更新当前状态。</summary>
    [Fact]
    public void ApplyLegacy_ConvertsHikvisionChannelToRtspUrl()
    {
        // room：新创建的 当前关联的教室。
        var room = new Room();

        RoomCameraConfig.ApplyLegacy(
            room, "192.168.1.64", 8000, 2, 1, "admin", "pwd", TestSecrets.Protector, string.Empty);

        Assert.Equal("rtsp://192.168.1.64:554/Streaming/Channels/201", room.CameraRtspUrl);
        Assert.Equal(8000, room.CameraPort);
        Assert.Equal(2, room.CameraChannel);
        Assert.Equal(1, room.CameraStream);
    }
}
