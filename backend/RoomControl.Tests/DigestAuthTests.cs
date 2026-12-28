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

    /// <summary>创建s Digest Header With Qop Auth。</summary>
    [Fact]
    public void CreatesDigestHeaderWithQopAuth()
    {
        // header：保存header值。
        var header = DigestAuth.CreateAuthorizationHeader(
            HikvisionChallenge,
            "admin",
            "Camera#2024",
            "GET",
            "/ISAPI/Streaming/channels/102/httpPreview",
            clientNonce: "0a1b2c3d4e5f6071",
            nonceCount: "00000002");

        Assert.NotNull(header);
        // expected：保存expected值。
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

    /// <summary>执行Omits Qop When Challenge Has None的具体处理。</summary>
    [Fact]
    public void OmitsQopWhenChallengeHasNone()
    {
        // header：保存header值。
        var header = DigestAuth.CreateAuthorizationHeader(
            "Digest realm=\"IP Camera\", nonce=\"abc123\", opaque=\"opaque-value\"",
            "admin",
            "secret",
            "GET",
            "/ISAPI/Streaming/channels/101/httpPreview",
            clientNonce: "cnonce-value");

        Assert.NotNull(header);
        // expected：保存expected值。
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

    /// <summary>判断是否支持Basic Challenge。</summary>
    [Fact]
    public void SupportsBasicChallenge()
    {
        // header：保存header值。
        var header = DigestAuth.CreateAuthorizationHeader(
            "Basic realm=\"IP Camera\"",
            "admin",
            "secret",
            "GET",
            "/ISAPI/Streaming/channels/101/httpPreview");

        // expected：保存expected值。
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret"));
        Assert.Equal($"Basic {expected}", header);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Negotiate")]
    /// <summary>执行Rejects Unsupported Challenges的具体处理。</summary>
    [InlineData("Digest realm=\"IP Camera\", nonce=\"abc\", algorithm=SHA-256")]
    /// <summary>执行Rejects Unsupported Challenges的具体处理。</summary>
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

    /// <summary>表示Compute Digest Response对应的数据。</summary>
    private static string ComputeDigestResponse(
        string username,
        string realm,
        string password,
        string nonce,
        string method,
        string requestUri,
        // clientNonce：保存client Nonce值。
        string? clientNonce = "0a1b2c3d4e5f6071",
        // nonceCount：nonce Count数量。
        string? nonceCount = "00000002")
    {
        // ha1：保存ha1值。
        var ha1 = Md5($"{username}:{realm}:{password}");
        // ha2：保存ha2值。
        var ha2 = Md5($"{method}:{requestUri}");
        return clientNonce is null
            ? Md5($"{ha1}:{nonce}:{ha2}")
            : Md5($"{ha1}:{nonce}:{nonceCount}:{clientNonce}:auth:{ha2}");
    }

    /// <summary>执行Md5的具体处理。</summary>
    private static string Md5(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
