using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证摄像头主机校验：允许局域网私有地址，拒绝本机、链路本地与多播等受限地址。</summary>
public sealed class RoomCameraConfigTests
{
    [Theory]
    [InlineData("192.168.1.64")]
    [InlineData("10.0.0.10")]
    [InlineData("172.16.5.4")]
    [InlineData("camera.example.com")]
    public void Apply_AllowsLanCameras(string host)
    {
        var room = new Room();

        RoomCameraConfig.Apply(room, host, 8000, 2, 1, "admin", "pwd", TestSecrets.Protector, string.Empty);

        Assert.Equal(host, room.CameraHost);
        Assert.Equal(8000, room.CameraPort);
        Assert.Equal("admin", room.CameraUsername);
        // 数据库只保存密文，读取时通过同一密钥环解密。
        Assert.NotEqual("pwd", room.CameraPassword);
        Assert.Equal("pwd", TestSecrets.Protector.Unprotect(room.CameraPassword));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    public void Apply_RejectsLocalAndMetadataAddresses(string host)
    {
        var room = new Room();

        Assert.Throws<ArgumentException>(
            () => RoomCameraConfig.Apply(room, host, 80, 1, 2, "admin", "pwd", TestSecrets.Protector, string.Empty));
    }

    [Fact]
    public void Apply_EmptyHostClearsConfig()
    {
        var room = new Room
        {
            CameraHost = "192.168.1.64",
            CameraPort = 8000,
            CameraUsername = "admin",
            CameraPassword = "pwd"
        };

        RoomCameraConfig.Apply(room, "  ", 80, 1, 2, null, null, TestSecrets.Protector, string.Empty);

        Assert.Equal(string.Empty, room.CameraHost);
        Assert.Equal(80, room.CameraPort);
        Assert.Equal(string.Empty, room.CameraUsername);
        Assert.Equal(string.Empty, room.CameraPassword);
    }
}
