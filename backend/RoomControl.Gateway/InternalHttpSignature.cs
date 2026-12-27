using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace RoomControl.Gateway;

/// <summary>
/// 为本机进程间内部 HTTP 提供 HMAC 请求签名、响应校验与重放保护，
/// 共享密钥不会出现在请求头或网络传输内容中。
/// </summary>
public static class InternalHttpSignature
{
    public const string TimestampHeader = "X-RoomControl-Timestamp";
    public const string NonceHeader = "X-RoomControl-Nonce";
    public const string SignatureHeader = "X-RoomControl-Signature";
    public const string ResponseSignatureHeader = "X-RoomControl-Response-Signature";
    private const string RequestDomain = "roomcontrol-internal-request-v1";
    private const string ResponseDomain = "roomcontrol-internal-response-v1";
    internal static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(1);

    public static Task<string> SignRequestAsync(
        HttpRequestMessage request,
        string key,
        CancellationToken cancellationToken = default) =>
        SignRequestAsync(request, Encoding.UTF8.GetBytes(key), cancellationToken);

    internal static async Task<string> SignRequestAsync(
        HttpRequestMessage request,
        byte[] keyBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.RequestUri
            ?? throw new InvalidOperationException("内部 HTTP 请求缺少绝对地址。");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var bodyHash = await ReplaceContentWithBufferedCopyAsync(request, cancellationToken);
        var signature = ComputeRequestSignature(
            keyBytes,
            request.Method.Method,
            target.PathAndQuery,
            timestamp,
            nonce,
            bodyHash);
        request.Headers.Remove(TimestampHeader);
        request.Headers.Remove(NonceHeader);
        request.Headers.Remove(SignatureHeader);
        request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp);
        request.Headers.TryAddWithoutValidation(NonceHeader, nonce);
        request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
        return nonce;
    }

    internal static bool VerifyResponse(HttpResponseMessage response, byte[] keyBytes, string nonce)
    {
        if (!response.Headers.TryGetValues(ResponseSignatureHeader, out var values))
        {
            return false;
        }

        var provided = values.FirstOrDefault() ?? string.Empty;
        var expected = ComputeResponseSignature(keyBytes, nonce, (int)response.StatusCode);
        return FixedTimeEquals(provided, expected);
    }

    internal static string ComputeRequestSignature(
        byte[] keyBytes,
        string method,
        string pathAndQuery,
        string timestamp,
        string nonce,
        string bodyHash)
    {
        var canonical = string.Join(
            '\n',
            RequestDomain,
            method.ToUpperInvariant(),
            pathAndQuery,
            timestamp,
            nonce,
            bodyHash);
        return ComputeHmac(keyBytes, canonical);
    }

    internal static string ComputeResponseSignature(byte[] keyBytes, string nonce, int statusCode)
    {
        var canonical = string.Join(
            '\n',
            ResponseDomain,
            nonce,
            statusCode.ToString(CultureInfo.InvariantCulture));
        return ComputeHmac(keyBytes, canonical);
    }

    internal static string ComputeBodyHash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task<string> ReplaceContentWithBufferedCopyAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Content is null)
        {
            return ComputeBodyHash(ReadOnlySpan<byte>.Empty);
        }

        var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var replacement = new ByteArrayContent(bytes);
        foreach (var header in request.Content.Headers)
        {
            if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        request.Content = replacement;
        return ComputeBodyHash(bytes);
    }

    private static string ComputeHmac(byte[] keyBytes, string canonical) =>
        Convert.ToBase64String(HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(canonical)));

    private static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return providedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}

/// <summary>为内部 HttpClient 添加请求签名并校验服务端响应签名。</summary>
public sealed class InternalHttpSignatureHandler : DelegatingHandler
{
    private readonly byte[] _keyBytes;

    public InternalHttpSignatureHandler(string key)
    {
        _keyBytes = Encoding.UTF8.GetBytes(key);
    }

    public InternalHttpSignatureHandler(string key, HttpMessageHandler innerHandler) : base(innerHandler)
    {
        _keyBytes = Encoding.UTF8.GetBytes(key);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var nonce = await InternalHttpSignature.SignRequestAsync(request, _keyBytes, cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);
        if (InternalHttpSignature.VerifyResponse(response, _keyBytes, nonce))
        {
            return response;
        }

        response.Dispose();
        throw new HttpRequestException("内部服务响应签名无效，可能连接到了伪造的本机服务。");
    }
}

public static class InternalHttpAuthenticationExtensions
{
    public static IApplicationBuilder UseInternalRequestAuthentication(
        this IApplicationBuilder app,
        string pathPrefix,
        string key)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            throw new ArgumentException("内部接口路径前缀不能为空。", nameof(pathPrefix));
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("内部接口共享密钥不能为空。", nameof(key));
        }

        var prefix = new PathString(pathPrefix);
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var nonceCache = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var requestCount = 0L;
        return app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(prefix))
            {
                await next(context);
                return;
            }

            var remoteAddress = context.Connection.RemoteIpAddress;
            if (!context.Request.IsHttps &&
                (remoteAddress is null || !IPAddress.IsLoopback(remoteAddress)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var timestamp = context.Request.Headers[InternalHttpSignature.TimestampHeader].ToString();
            var nonce = context.Request.Headers[InternalHttpSignature.NonceHeader].ToString();
            var provided = context.Request.Headers[InternalHttpSignature.SignatureHeader].ToString();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var maxSkew = (long)InternalHttpSignature.AllowedClockSkew.TotalSeconds;
            if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var timestampValue) ||
                timestampValue < now - maxSkew || timestampValue > now + maxSkew ||
                nonce.Length is < 16 or > 128 || string.IsNullOrWhiteSpace(provided))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            context.Request.EnableBuffering();
            var bodyHash = await SHA256.HashDataAsync(context.Request.Body, context.RequestAborted);
            if (context.Request.Body.CanSeek)
            {
                context.Request.Body.Position = 0;
            }

            var pathAndQuery =
                context.Request.PathBase.Add(context.Request.Path).ToUriComponent() +
                context.Request.QueryString.ToUriComponent();
            var expected = InternalHttpSignature.ComputeRequestSignature(
                keyBytes,
                context.Request.Method,
                pathAndQuery,
                timestamp,
                nonce,
                Convert.ToHexString(bodyHash));
            if (!FixedTimeEquals(provided, expected) ||
                !nonceCache.TryAdd(nonce, now + maxSkew * 2))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if ((Interlocked.Increment(ref requestCount) & 63) == 0)
            {
                foreach (var entry in nonceCache)
                {
                    if (entry.Value <= now)
                    {
                        nonceCache.TryRemove(entry.Key, out _);
                    }
                }
            }

            context.Response.OnStarting(() =>
            {
                context.Response.Headers[InternalHttpSignature.ResponseSignatureHeader] =
                    InternalHttpSignature.ComputeResponseSignature(
                        keyBytes,
                        nonce,
                        context.Response.StatusCode);
                return Task.CompletedTask;
            });
            await next(context);
        });
    }

    private static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return providedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
