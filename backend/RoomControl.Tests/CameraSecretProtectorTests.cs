using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证摄像头密码的加密格式、旧版明文兼容与损坏密文的降级行为。</summary>
public sealed class CameraSecretProtectorTests
{
    /// <summary>执行Protect_Round Trips And Marks Value As Protected的具体处理。</summary>
    [Fact]
    public void Protect_RoundTripsAndMarksValueAsProtected()
    {
        // protectedValue：保存protected Value值。
        var protectedValue = TestSecrets.Protector.Protect("Camera#2024");

        Assert.True(TestSecrets.Protector.IsProtected(protectedValue));
        Assert.StartsWith("dp:v1:", protectedValue);
        Assert.DoesNotContain("Camera#2024", protectedValue);
        Assert.Equal("Camera#2024", TestSecrets.Protector.Unprotect(protectedValue));
    }

    /// <summary>执行Protect_Empty Value Stays Empty的具体处理。</summary>
    [Fact]
    public void Protect_EmptyValueStaysEmpty()
    {
        Assert.Equal(string.Empty, TestSecrets.Protector.Protect(string.Empty));
        Assert.False(TestSecrets.Protector.IsProtected(string.Empty));
    }

    /// <summary>执行Unprotect_Legacy Plaintext Returns Value Unchanged的具体处理。</summary>
    [Fact]
    public void Unprotect_LegacyPlaintextReturnsValueUnchanged()
    {
        Assert.False(TestSecrets.Protector.IsProtected("Camera#2024"));
        Assert.Equal("Camera#2024", TestSecrets.Protector.Unprotect("Camera#2024"));
    }

    /// <summary>执行Unprotect_Invalid Ciphertext Falls Back To Empty的具体处理。</summary>
    [Fact]
    public void Unprotect_InvalidCiphertextFallsBackToEmpty()
    {
        Assert.Equal(string.Empty, TestSecrets.Protector.Unprotect("dp:v1:not-a-valid-payload"));
    }
}
