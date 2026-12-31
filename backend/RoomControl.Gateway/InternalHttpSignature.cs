using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace RoomControl.Gateway;

/// <summary>
/// 为本机进程间内部 HTTP 提供 HMAC 请求签名、响应校验与重放保护，
/// 共享密钥不会出现在请求头或网络传输内容中。
/// </summary>
public static class InternalHttpSignature
{
    /// <summary>请求时间戳头，值为 UTC Unix 秒。</summary>
    public const string TimestampHeader = "X-RoomControl-Timestamp";
    /// <summary>请求随机数头，每次请求唯一，用于服务端重放防护与响应签名绑定。</summary>
    public const string NonceHeader = "X-RoomControl-Nonce";
    /// <summary>请求 HMAC 签名头。</summary>
    public const string SignatureHeader = "X-RoomControl-Signature";
    /// <summary>响应 HMAC 签名头，绑定请求 nonce 与响应状态码。</summary>
    public const string ResponseSignatureHeader = "X-RoomControl-Response-Signature";
    /// <summary>请求签名域分隔标签，防止请求与响应签名原文互相复用。</summary>
    private const string RequestDomain = "roomcontrol-internal-request-v1";
    /// <summary>响应签名域分隔标签。</summary>
    private const string ResponseDomain = "roomcontrol-internal-response-v1";
    /// <summary>请求时间戳允许的最大时钟偏差，超出视为过期或伪造请求。</summary>
    internal static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>为内部 HTTP 请求附加时间戳、随机数与 HMAC 签名头，返回本次请求的 nonce 以便校验响应。</summary>
    /// <param name="request">待签名的请求，需具有绝对 RequestUri。</param>
    /// <param name="key">内部接口共享密钥。</param>
    /// <param name="cancellationToken">读取并缓冲请求体时使用的取消令牌。</param>
    /// <returns>写入请求头的随机数 nonce。</returns>
    public static Task<string> SignRequestAsync(
        HttpRequestMessage request,
        string key,
        CancellationToken cancellationToken = default) =>
        SignRequestAsync(request, Encoding.UTF8.GetBytes(key), cancellationToken);

    /// <summary>使用已编码的密钥字节为请求签名，并返回随机数 nonce。</summary>
    internal static async Task<string> SignRequestAsync(
        HttpRequestMessage request,
        byte[] keyBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.RequestUri
            ?? throw new InvalidOperationException("内部 HTTP 请求缺少绝对地址。");
        // 时间戳为 UTC Unix 秒，服务端据此限制请求有效窗口。
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        // 128 位随机 nonce 转十六进制字符串，服务端登记后拒绝重复使用。
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        // 先缓冲请求体以计算 SHA-256，同时使后续发送可以重新读取内容。
        var bodyHash = await ReplaceContentWithBufferedCopyAsync(request, cancellationToken);
        var signature = ComputeRequestSignature(
            keyBytes,
            request.Method.Method,
            target.PathAndQuery,
            timestamp,
            nonce,
            bodyHash);
        // 移除已有签名头，避免重复或残留头干扰服务端校验。
        request.Headers.Remove(TimestampHeader);
        request.Headers.Remove(NonceHeader);
        request.Headers.Remove(SignatureHeader);
        request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp);
        request.Headers.TryAddWithoutValidation(NonceHeader, nonce);
        request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
        return nonce;
    }

    /// <summary>校验响应签名是否与请求 nonce、响应状态码及共享密钥匹配。</summary>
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

    /// <summary>按固定字段顺序构造请求签名原文并计算 HMAC。</summary>
    internal static string ComputeRequestSignature(
        byte[] keyBytes,
        string method,
        string pathAndQuery,
        string timestamp,
        string nonce,
        string bodyHash)
    {
        // 各字段以换行分隔，固定包含域标签、方法、路径查询、时间戳、nonce 与请求体哈希。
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

    /// <summary>计算绑定请求 nonce 与响应状态码的响应签名。</summary>
    internal static string ComputeResponseSignature(byte[] keyBytes, string nonce, int statusCode)
    {
        // 响应签名只覆盖本次请求 nonce 与状态码，确保响应确实对应原请求。
        var canonical = string.Join(
            '\n',
            ResponseDomain,
            nonce,
            statusCode.ToString(CultureInfo.InvariantCulture));
        return ComputeHmac(keyBytes, canonical);
    }

    /// <summary>计算请求体的 SHA-256 十六进制哈希。</summary>
    internal static string ComputeBodyHash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>将请求体读入内存并替换为可重复读取的字节内容，同时返回其 SHA-256 哈希。</summary>
    private static async Task<string> ReplaceContentWithBufferedCopyAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Content is null)
        {
            return ComputeBodyHash(ReadOnlySpan<byte>.Empty);
        }

        var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        // 用缓冲字节重建内容以保留可重放性；除 Content-Length 外复制原内容头，长度由新内容自动生成。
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

    /// <summary>使用 HMAC-SHA256 计算签名并以 Base64 编码输出。</summary>
    private static string ComputeHmac(byte[] keyBytes, string canonical) =>
        Convert.ToBase64String(HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(canonical)));

    /// <summary>常量时间比较提供的签名与期望签名，降低时序侧信道风险。</summary>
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
    /// <summary>共享密钥的 UTF-8 字节，供每次请求签名与响应校验复用。</summary>
    private readonly byte[] _keyBytes;

    /// <summary>使用共享密钥创建签名处理器，内部处理器由 HttpClient 默认链提供。</summary>
    public InternalHttpSignatureHandler(string key)
    {
        _keyBytes = Encoding.UTF8.GetBytes(key);
    }

    /// <summary>使用共享密钥与指定内部处理器创建签名处理器。</summary>
    public InternalHttpSignatureHandler(string key, HttpMessageHandler innerHandler) : base(innerHandler)
    {
        _keyBytes = Encoding.UTF8.GetBytes(key);
    }

    /// <summary>发送前为请求附加签名，收到响应后校验服务端响应签名，校验失败则丢弃响应。</summary>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // nonce 绑定本次请求，响应签名必须使用同一 nonce 才能通过校验。
        var nonce = await InternalHttpSignature.SignRequestAsync(request, _keyBytes, cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);
        if (InternalHttpSignature.VerifyResponse(response, _keyBytes, nonce))
        {
            return response;
        }

        // 响应签名无效可能意味着连到伪造的本机服务，释放响应且不交给调用方读取。
        response.Dispose();
        throw new HttpRequestException("内部服务响应签名无效，可能连接到了伪造的本机服务。");
    }
}

/// <summary>注册内部接口请求签名校验、重放防护与响应签名中间件。</summary>
public static class InternalHttpAuthenticationExtensions
{
    /// <summary>为指定路径前缀启用内部请求认证；校验时间戳、nonce、HMAC 签名与请求体哈希。</summary>
    /// <param name="app">应用管道构建器。</param>
    /// <param name="pathPrefix">需要保护并签名的内部接口路径前缀。</param>
    /// <param name="key">客户端与服务端共享的签名密钥。</param>
    /// <returns>应用管道构建器，便于链式调用。</returns>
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
        // 记录已使用 nonce 及其过期时间戳（Unix 秒），用于拒绝重放请求。
        var nonceCache = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var requestCount = 0L;
        // 内部接口只传输小体积命令与目录查询，限制请求体避免在验签前被大包占用内存。
        const long maxInternalBodyBytes = 1024 * 1024;
        // 每个来源地址每分钟最多接受的内部请求数，避免未认证请求驱动请求体缓冲与哈希计算。
        const int maxRequestsPerMinute = 1200;
        var rateWindows = new ConcurrentDictionary<string, RateWindow>(StringComparer.Ordinal);
        return app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(prefix))
            {
                await next(context);
                return;
            }

            // 在读取请求体与验签前先做轻量级固定窗口限流。
            var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rateKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var window = rateWindows.GetOrAdd(rateKey, _ => new RateWindow { WindowStart = nowSeconds });
            lock (window)
            {
                if (nowSeconds - window.WindowStart >= 60)
                {
                    window.WindowStart = nowSeconds;
                    window.Count = 0;
                }
                if (++window.Count > maxRequestsPerMinute)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }
            }

            if (context.Request.ContentLength is > maxInternalBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySizeFeature)
            {
                bodySizeFeature.MaxRequestBodySize = maxInternalBodyBytes;
            }

            // 未启用 HTTPS 时仅允许本机回环地址，避免内部接口暴露给远程主机。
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
            // 时间戳需落在允许偏差内，nonce 长度受限且签名头不能为空，否则直接拒绝。
            if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var timestampValue) ||
                timestampValue < now - maxSkew || timestampValue > now + maxSkew ||
                nonce.Length is < 16 or > 128 || string.IsNullOrWhiteSpace(provided))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            // 启用缓冲以读取请求体计算哈希，并回卷流位置供后续处理器正常读取。
            context.Request.EnableBuffering();
            var bodyHash = await SHA256.HashDataAsync(context.Request.Body, context.RequestAborted);
            if (context.Request.Body.CanSeek)
            {
                context.Request.Body.Position = 0;
            }

            // 签名路径需覆盖 PathBase、Path 与 QueryString，与客户端构造的 PathAndQuery 一致。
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
            // 先常量时间比对签名，再登记 nonce；签名错误或 nonce 已存在（重放）均返回 401。
            if (!FixedTimeEquals(provided, expected) ||
                !nonceCache.TryAdd(nonce, now + maxSkew * 2))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            // 每 64 次请求顺带清理过期 nonce，控制缓存大小且无需后台定时任务。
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

            // 响应开始前写入响应签名，绑定请求 nonce 与最终状态码供客户端验签。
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

    /// <summary>常量时间比较请求签名，避免按字节提前退出造成时序侧信道。</summary>
    private static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return providedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    /// <summary>内部接口按来源计数的固定时间窗口限流状态。</summary>
    private sealed class RateWindow
    {
        public long WindowStart;
        public int Count;
    }
}
