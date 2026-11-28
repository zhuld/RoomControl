using System.Security.Cryptography;
using System.Text;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Tests;

/// <summary>验证海康摄像头 Digest/Basic 认证头的计算，避免长连接代理因算法偏差反复 401。</summary>
public sealed class DigestAuthTests
{
    // 海康 ISAPI 的典型挑战：qop="auth"、MD5、带 realm 与 nonce，无 opaque。
    private const string HikvisionChallenge =
        "Digest qop=\"auth\", realm=\"IP Camera(C12345678)\", nonce=\"f1a2b3c4d5e6f7\", stale=\"FALSE\"";

    [Fact]
    public void CreatesDigestHeaderWithQopAuth()
    {
        var header = DigestAuth.CreateAuthorizationHeader(
            HikvisionChallenge,
            "admin",
            "Camera#2024",
            "GET",
            "/ISAPI/Streaming/channels/102/httpPreview",
            clientNonce: "0a1b2c3d4e5f6071",
            nonceCount: "00000002");

        Assert.NotNull(header);
        var expected = ComputeDigestResponse(
            "admin",
            "IP Camera(C12345678)",
            "Camera#2024",
            "f1a2b3c4d5e6f7",
            "GET",
            "/ISAPI/Streaming/channels/102/httpPreview",
            "0a1b2c3d4e5f6071",
            "00000002");
        Assert.Contains($"response=\"{expected}\"", header);
        Assert.Contains("username=\"admin\"", header);
        Assert.Contains("uri=\"/ISAPI/Streaming/channels/102/httpPreview\"", header);
        Assert.Contains("qop=auth", header);
        Assert.Contains("nc=00000002", header);
        Assert.Contains("cnonce=\"0a1b2c3d4e5f6071\"", header);
        Assert.Contains("algorithm=MD5", header);
    }

    [Fact]
    public void OmitsQopWhenChallengeHasNone()
    {
        var header = DigestAuth.CreateAuthorizationHeader(
            "Digest realm=\"IP Camera\", nonce=\"abc123\", opaque=\"opaque-value\"",
            "admin",
            "secret",
            "GET",
            "/ISAPI/Streaming/channels/101/httpPreview",
            clientNonce: "cnonce-value");

        Assert.NotNull(header);
        var expected = ComputeDigestResponse(
            "admin",
            "IP Camera",
            "secret",
            "abc123",
            "GET",
            "/ISAPI/Streaming/channels/101/httpPreview",
            clientNonce: null,
            nonceCount: null);
        Assert.Contains($"response=\"{expected}\"", header);
        Assert.DoesNotContain("qop=", header);
        Assert.Contains("opaque=\"opaque-value\"", header);
    }

    [Fact]
    public void SupportsBasicChallenge()
    {
        var header = DigestAuth.CreateAuthorizationHeader(
            "Basic realm=\"IP Camera\"",
            "admin",
            "secret",
            "GET",
            "/ISAPI/Streaming/channels/101/httpPreview");

        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret"));
        Assert.Equal($"Basic {expected}", header);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Negotiate")]
    [InlineData("Digest realm=\"IP Camera\", nonce=\"abc\", algorithm=SHA-256")]
    [InlineData("Digest realm=\"IP Camera\"")]
    public void RejectsUnsupportedChallenges(string? challenge)
    {
        Assert.Null(DigestAuth.CreateAuthorizationHeader(
            challenge,
            "admin",
            "secret",
            "GET",
            "/ISAPI/Streaming/channels/101/httpPreview"));
    }

    private static string ComputeDigestResponse(
        string username,
        string realm,
        string password,
        string nonce,
        string method,
        string requestUri,
        string? clientNonce = "0a1b2c3d4e5f6071",
        string? nonceCount = "00000002")
    {
        var ha1 = Md5($"{username}:{realm}:{password}");
        var ha2 = Md5($"{method}:{requestUri}");
        return clientNonce is null
            ? Md5($"{ha1}:{nonce}:{ha2}")
            : Md5($"{ha1}:{nonce}:{nonceCount}:{clientNonce}:auth:{ha2}");
    }

    private static string Md5(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
