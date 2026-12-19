using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Integrations;

/// <summary>通过海康 ISAPI 检测和控制摄像头云台。</summary>
public sealed class IsapiPtzClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private readonly HttpClient _http;
    private readonly ILogger<IsapiPtzClient> _logger;
    private readonly TimeSpan _stopDelay;
    private readonly ConcurrentDictionary<string, MotionState> _motions = new(StringComparer.OrdinalIgnoreCase);

    public IsapiPtzClient(ILogger<IsapiPtzClient> logger)
        : this(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) },
            logger, TimeSpan.FromSeconds(5))
    {
    }

    internal IsapiPtzClient(HttpMessageHandler handler, ILogger<IsapiPtzClient> logger, TimeSpan stopDelay)
    {
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024
        };
        _logger = logger;
        _stopDelay = stopDelay;
    }

    public async Task<bool> SupportsPtzAsync(string host, int channel, string username, string password,
        CancellationToken cancellationToken)
    {
        var uri = Endpoint(host, channel, "capabilities");
        using var response = await SendAsync(uri, HttpMethod.Get, null, username, password, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return false;
        }
        var document = await ReadResponseAsync(response, cancellationToken);
        var root = document.Root;
        if (root?.Name.LocalName is not ("PTZChanelCap" or "PTZChannelCap"))
        {
            throw new CameraUnavailableException("摄像头 ISAPI PTZ 能力响应无效。");
        }
        return root.Elements().Any(element =>
            element.Name.LocalName is "ContinuousPanTiltSpace" or "ContinuousZoomSpace" &&
            element.Descendants().Any(range => range.Name.LocalName is "XRange" or "YRange" or "ZRange" &&
                HasMovementRange(range)));
    }

    public async Task MoveAsync(string host, int channel, string username, string password,
        CameraPtzDirection direction, bool moving, CancellationToken cancellationToken)
    {
        var state = _motions.GetOrAdd($"{host}\n{channel}", _ => new MotionState());
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (moving)
            {
                state.StopTimer?.Cancel();
                var timer = new CancellationTokenSource();
                state.StopTimer = timer;
                _ = StopAfterDelayAsync(state, timer, host, channel, username, password);
            }

            await SendMovementAsync(host, channel, username, password, direction, moving, cancellationToken);
            if (!moving)
            {
                state.StopTimer?.Cancel();
                state.StopTimer = null;
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>保存或调用指定编号的海康预置位。</summary>
    public async Task PresetAsync(string host, int channel, string username, string password, int presetId,
        bool save, CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(presetId));
        var state = _motions.GetOrAdd($"{host}\n{channel}", _ => new MotionState());
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (state.StopTimer is not null)
            {
                await SendMovementAsync(host, channel, username, password, CameraPtzDirection.Up, false, cancellationToken);
                state.StopTimer.Cancel();
                state.StopTimer = null;
            }
            var body = save
                ? new XElement("PTZPreset", new XElement("enabled", true), new XElement("id", presetId),
                    new XElement("presetName", $"RoomControl {presetId}")).ToString(SaveOptions.DisableFormatting)
                : null;
            var operation = save ? $"presets/{presetId}" : $"presets/{presetId}/goto";
            using var response = await SendAsync(Endpoint(host, channel, operation), HttpMethod.Put,
                body, username, password, cancellationToken);
            await ReadResponseAsync(response, cancellationToken);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task StopAfterDelayAsync(MotionState state, CancellationTokenSource timer,
        string host, int channel, string username, string password)
    {
        try
        {
            await Task.Delay(_stopDelay, timer.Token);
            await state.Gate.WaitAsync(timer.Token);
            try
            {
                if (state.StopTimer != timer) return;
                try
                {
                    await SendMovementAsync(host, channel, username, password, CameraPtzDirection.Up, false,
                        CancellationToken.None);
                }
                catch (CameraUnavailableException error)
                {
                    _logger.LogWarning(error, "ISAPI PTZ 自动停止失败，摄像头 {Host} 通道 {Channel}", host, channel);
                }
                state.StopTimer = null;
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
        }
        finally
        {
            timer.Dispose();
        }
    }

    private async Task SendMovementAsync(string host, int channel, string username, string password,
        CameraPtzDirection direction, bool moving, CancellationToken cancellationToken)
    {
        var (pan, tilt, zoom) = moving ? direction switch
        {
            CameraPtzDirection.Up => (0, 50, 0),
            CameraPtzDirection.Down => (0, -50, 0),
            CameraPtzDirection.Left => (-50, 0, 0),
            CameraPtzDirection.Right => (50, 0, 0),
            CameraPtzDirection.ZoomIn => (0, 0, 50),
            CameraPtzDirection.ZoomOut => (0, 0, -50),
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        } : (0, 0, 0);
        var body = new XElement("PTZData", new XElement("pan", pan), new XElement("tilt", tilt),
            new XElement("zoom", zoom)).ToString(SaveOptions.DisableFormatting);
        using var response = await SendAsync(Endpoint(host, channel, "continuous"), HttpMethod.Put,
            body, username, password, cancellationToken);
        await ReadResponseAsync(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, HttpMethod method, string? body,
        string username, string password, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            var response = await SendRequestAsync(uri, method, body, null, timeout.Token);
            if (response.StatusCode != HttpStatusCode.Unauthorized || username.Length == 0) return response;

            var challenge = response.Headers.WwwAuthenticate.Select(header => header.ToString())
                .FirstOrDefault(value => value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
                ?? response.Headers.WwwAuthenticate.Select(header => header.ToString())
                    .FirstOrDefault(value => value.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));
            var authorization = DigestAuth.CreateAuthorizationHeader(challenge, username, password, method.Method,
                uri.PathAndQuery);
            response.Dispose();
            if (authorization is null)
                throw new CameraUnavailableException("摄像头 ISAPI 认证方式不受支持。");
            return await SendRequestAsync(uri, method, body, authorization, timeout.Token);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("摄像头 ISAPI PTZ 请求超时。", error);
        }
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接摄像头 ISAPI 服务。", error);
        }
    }

    private async Task<HttpResponseMessage> SendRequestAsync(Uri uri, HttpMethod method, string? body,
        string? authorization, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/xml");
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    private static async Task<XDocument> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new CameraUnavailableException($"摄像头 ISAPI 服务返回 HTTP {(int)response.StatusCode}。");
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
            if (document.Root?.Name.LocalName == "ResponseStatus")
            {
                var code = document.Root.Elements().FirstOrDefault(item => item.Name.LocalName == "statusCode")?.Value;
                if (code is not ("0" or "1"))
                    throw new CameraUnavailableException($"摄像头拒绝了 ISAPI PTZ 请求（状态 {code ?? "未知"}）。");
            }
            return document;
        }
        catch (XmlException error)
        {
            throw new CameraUnavailableException("摄像头 ISAPI 服务返回了无效响应。", error);
        }
    }

    private static bool HasMovementRange(XElement range)
    {
        var min = range.Attribute("min")?.Value ?? range.Elements().FirstOrDefault(e => e.Name.LocalName == "Min")?.Value;
        var max = range.Attribute("max")?.Value ?? range.Elements().FirstOrDefault(e => e.Name.LocalName == "Max")?.Value;
        return double.TryParse(min, NumberStyles.Float, CultureInfo.InvariantCulture, out var minimum) &&
            double.TryParse(max, NumberStyles.Float, CultureInfo.InvariantCulture, out var maximum) &&
            (minimum < 0 || maximum > 0) && minimum < maximum;
    }

    private static Uri Endpoint(string host, int channel, string operation) =>
        new UriBuilder(Uri.UriSchemeHttp, host, 80, $"/ISAPI/PTZCtrl/channels/{channel}/{operation}").Uri;

    public void Dispose() => _http.Dispose();

    private sealed class MotionState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public CancellationTokenSource? StopTimer { get; set; }
    }
}
