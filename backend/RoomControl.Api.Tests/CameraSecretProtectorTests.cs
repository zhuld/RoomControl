using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证摄像头密码的加密格式、旧版明文兼容与损坏密文的降级行为。</summary>
public sealed class CameraSecretProtectorTests
{
    [Fact]
    public void Protect_RoundTripsAndMarksValueAsProtected()
    {
        var protectedValue = TestSecrets.Protector.Protect("Camera#2024");

        Assert.True(TestSecrets.Protector.IsProtected(protectedValue));
        Assert.StartsWith("dp:v1:", protectedValue);
        Assert.DoesNotContain("Camera#2024", protectedValue);
        Assert.Equal("Camera#2024", TestSecrets.Protector.Unprotect(protectedValue));
    }

    [Fact]
    public void Protect_EmptyValueStaysEmpty()
    {
        Assert.Equal(string.Empty, TestSecrets.Protector.Protect(string.Empty));
        Assert.False(TestSecrets.Protector.IsProtected(string.Empty));
    }

    [Fact]
    public void Unprotect_LegacyPlaintextReturnsValueUnchanged()
    {
        Assert.False(TestSecrets.Protector.IsProtected("Camera#2024"));
        Assert.Equal("Camera#2024", TestSecrets.Protector.Unprotect("Camera#2024"));
    }

    [Fact]
    public void Unprotect_InvalidCiphertextFallsBackToEmpty()
    {
        Assert.Equal(string.Empty, TestSecrets.Protector.Unprotect("dp:v1:not-a-valid-payload"));
    }
}
