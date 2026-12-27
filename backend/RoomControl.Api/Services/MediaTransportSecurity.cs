using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RoomControl.Api.Services;

public static class MediaTransportSecurity
{
    public const string HeaderName = "X-RoomControl-Media-Key";

    public static Uri ValidateEndpoint(string? value, string setting)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/")
            throw new InvalidOperationException($"{setting} 必须是有效的 HTTP(S) 地址。");

        if (uri.Scheme == Uri.UriSchemeHttp &&
            !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(uri.Host, out var address) || !IPAddress.IsLoopback(address)))
            throw new InvalidOperationException($"{setting} 使用 HTTP 时必须是 loopback 地址；跨主机必须使用 HTTPS。");

        return uri;
    }

    public static string ValidateKey(string? value, string setting)
    {
        if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) < 32)
            throw new InvalidOperationException($"{setting} 必须至少包含 32 个 UTF-8 字节。");
        return value;
    }

    public static bool IsAuthorized(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return providedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
