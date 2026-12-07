using System.Net;

namespace RoomControl.Api.Integrations;

/// <summary>一台海康威视摄像头的预览参数；主机地址为空表示未接入。</summary>
public sealed record HikvisionCameraSettings(
    string Host,
    int Port,
    int Channel,
    int Stream,
    string Username,
    string Password);

/// <summary>摄像头无法访问、认证失败或返回非图像内容时抛出，API 将其映射为 503 响应。</summary>
public sealed class CameraUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>已经建立的预览流；释放时一并断开与摄像头的长连接。</summary>
public sealed class CameraPreviewStream : IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _lifetime;

    internal CameraPreviewStream(HttpResponseMessage response, CancellationTokenSource lifetime, Stream content)
    {
        _response = response;
        _lifetime = lifetime;
        Content = content;
        ContentType = response.Content.Headers.ContentType?.ToString() ?? "multipart/x-mixed-replace";
    }

    /// <summary>摄像头返回的 MJPEG（multipart）或单帧 JPEG 内容。</summary>
    public Stream Content { get; }

    public string ContentType { get; }

    public void Dispose()
    {
        Content.Dispose();
        _response.Dispose();
        _lifetime.Dispose();
    }
}

/// <summary>
/// 通过海康 ISAPI 的 httpPreview 取 MJPEG 预览流，并自动完成 Digest / Basic 认证。
/// 浏览器无法播放 RTSP，因此由服务端转发摄像头画面，前端用 &lt;img&gt; 直接显示。
/// </summary>
public sealed class HikvisionCameraClient : IDisposable
{
    // 只限制“等到响应头”的时间：正文是长连接，不能整体超时，否则画面会被定时掐断。
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;

    public HikvisionCameraClient()
        : this(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AllowAutoRedirect = false,
        })
    {
    }

    internal HikvisionCameraClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>ISAPI 预览地址：通道编号 = 通道号 × 100 + 码流（1 主码流、2 子码流），如 1 号通道子码流为 102。</summary>
    private static Uri PreviewUri(HikvisionCameraSettings settings) =>
        new($"http://{settings.Host}:{settings.Port}/ISAPI/Streaming/channels/{settings.Channel * 100 + settings.Stream}/httpPreview");

    /// <summary>打开预览流；调用方负责释放返回的流。</summary>
    public async Task<CameraPreviewStream> OpenPreviewAsync(
        HikvisionCameraSettings settings,
        CancellationToken cancellationToken)
    {
        var uri = PreviewUri(settings);
        // 先发无凭据请求取得认证挑战：部分摄像头允许匿名访问，此时第一轮结果即可直接使用。
        var (probe, probeLifetime) = await SendAsync(uri, authorization: null, cancellationToken);
        if (probe.StatusCode != HttpStatusCode.Unauthorized)
        {
            EnsureUsable(probe, settings);
            return await CreatePreviewAsync(probe, probeLifetime, cancellationToken);
        }

        var challenge = probe.Headers.WwwAuthenticate
            .Select(header => header.ToString())
            .FirstOrDefault(value =>
                value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));
        probe.Dispose();
        probeLifetime.Dispose();
        if (challenge is null)
        {
            throw new CameraUnavailableException("摄像头返回的认证方式不可用，请确认已开启 HTTP 认证。");
        }

        var authorization = DigestAuth.CreateAuthorizationHeader(
            challenge,
            settings.Username,
            settings.Password,
            "GET",
            uri.PathAndQuery);
        if (authorization is null)
        {
            throw new CameraUnavailableException("摄像头要求的认证方式不受支持，仅支持 Basic 与 Digest(MD5)。");
        }

        var (response, lifetime) = await SendAsync(uri, authorization, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            lifetime.Dispose();
            throw new CameraUnavailableException("摄像头认证失败，请检查用户名与密码。");
        }

        EnsureUsable(response, settings);
        return await CreatePreviewAsync(response, lifetime, cancellationToken);
    }

    public void Dispose() => _http.Dispose();

    private static async Task<CameraPreviewStream> CreatePreviewAsync(
        HttpResponseMessage response,
        CancellationTokenSource lifetime,
        CancellationToken cancellationToken)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new CameraPreviewStream(response, lifetime, stream);
        }
        catch
        {
            response.Dispose();
            lifetime.Dispose();
            throw;
        }
    }

    private async Task<(HttpResponseMessage Response, CancellationTokenSource Lifetime)> SendAsync(
        Uri uri,
        string? authorization,
        CancellationToken cancellationToken)
    {
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(HeaderTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        try
        {
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lifetime.Token);
            // 响应头已到，停掉计时器；之后的正文继续按摄像头节奏流式读取。
            lifetime.CancelAfter(Timeout.Infinite);
            return (response, lifetime);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            lifetime.Dispose();
            throw new CameraUnavailableException($"摄像头 {uri.Host}:{uri.Port} 响应超时。", error);
        }
        catch (HttpRequestException error)
        {
            lifetime.Dispose();
            throw new CameraUnavailableException(
                $"无法连接摄像头 {uri.Host}:{uri.Port}：{error.InnerException?.Message ?? error.Message}", error);
        }
    }

    private static void EnsureUsable(HttpResponseMessage response, HikvisionCameraSettings settings)
    {
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new CameraUnavailableException($"摄像头 {settings.Host}:{settings.Port} 返回 HTTP {status}。");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null &&
            !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            response.Dispose();
            throw new CameraUnavailableException($"摄像头的预览地址返回了 {mediaType}，请确认通道号与码流。");
        }
    }
}
