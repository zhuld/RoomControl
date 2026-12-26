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
    /// <summary>保存用于Request Timeout的类型级状态。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    /// <summary>保存所属实例的http状态。</summary>
    private readonly HttpClient _http;
    /// <summary>保存所属实例的logger状态。</summary>
    private readonly ILogger<IsapiPtzClient> _logger;
    /// <summary>保存所属实例的stop Delay状态。</summary>
    private readonly TimeSpan _stopDelay;
    private readonly ConcurrentDictionary<string, MotionState> _motions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>判断是否满足Isapi Ptz Client条件。</summary>
    public IsapiPtzClient(ILogger<IsapiPtzClient> logger)
        : this(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) },
            logger, TimeSpan.FromSeconds(5))
    {
    }

    /// <summary>判断是否满足Isapi Ptz Client条件。</summary>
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

    /// <summary>判断是否支持Ptz。</summary>
    public async Task<bool> SupportsPtzAsync(string host, int channel, string username, string password,
        CancellationToken cancellationToken)
    {
        // uri：用于请求或匹配的 URI。
        var uri = Endpoint(host, channel, "capabilities");
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(uri, HttpMethod.Get, null, username, password, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return false;
        }
        // document：异步操作返回的 已解析的结构化文档。
        var document = await ReadResponseAsync(response, cancellationToken);
        // root：目录或查找范围的根路径。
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

    /// <summary>执行移动Move处理。</summary>
    public async Task MoveAsync(string host, int channel, string username, string password,
        CameraPtzDirection direction, bool moving, CancellationToken cancellationToken)
    {
        // state：保存state值。
        var state = _motions.GetOrAdd($"{host}\n{channel}", _ => new MotionState());
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (moving)
            {
                state.StopTimer?.Cancel();
                // timer：保存timer值。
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
        // state：保存state值。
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
            // body：保存body值。
            var body = save
                ? new XElement("PTZPreset", new XElement("enabled", true), new XElement("id", presetId),
                    new XElement("presetName", $"RoomControl {presetId}")).ToString(SaveOptions.DisableFormatting)
                : null;
            // operation：保存operation值。
            var operation = save ? $"presets/{presetId}" : $"presets/{presetId}/goto";
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await SendAsync(Endpoint(host, channel, operation), HttpMethod.Put,
                body, username, password, cancellationToken);
            await ReadResponseAsync(response, cancellationToken);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>执行停止After Delay处理。</summary>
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
                // error：当前捕获并用于诊断的异常对象。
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

    /// <summary>发送Movement并处理远端响应。</summary>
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
        // body：保存body值。
        var body = new XElement("PTZData", new XElement("pan", pan), new XElement("tilt", tilt),
            new XElement("zoom", zoom)).ToString(SaveOptions.DisableFormatting);
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(Endpoint(host, channel, "continuous"), HttpMethod.Put,
            body, username, password, cancellationToken);
        await ReadResponseAsync(response, cancellationToken);
    }

    /// <summary>发送Send并处理远端响应。</summary>
    private async Task<HttpResponseMessage> SendAsync(Uri uri, HttpMethod method, string? body,
        string username, string password, CancellationToken cancellationToken)
    {
        // timeout：等待操作结果的超时期限。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            // response：异步操作返回的 远端或方法返回的响应对象。
            var response = await SendRequestAsync(uri, method, body, null, timeout.Token);
            if (response.StatusCode != HttpStatusCode.Unauthorized || username.Length == 0) return response;

            // challenge：保存challenge值。
            var challenge = response.Headers.WwwAuthenticate.Select(header => header.ToString())
                .FirstOrDefault(value => value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
                ?? response.Headers.WwwAuthenticate.Select(header => header.ToString())
                    .FirstOrDefault(value => value.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));
            // authorization：保存authorization值。
            var authorization = DigestAuth.CreateAuthorizationHeader(challenge, username, password, method.Method,
                uri.PathAndQuery);
            response.Dispose();
            if (authorization is null)
                throw new CameraUnavailableException("摄像头 ISAPI 认证方式不受支持。");
            return await SendRequestAsync(uri, method, body, authorization, timeout.Token);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("摄像头 ISAPI PTZ 请求超时。", error);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接摄像头 ISAPI 服务。", error);
        }
    }

    /// <summary>发送Request并处理远端响应。</summary>
    private async Task<HttpResponseMessage> SendRequestAsync(Uri uri, HttpMethod method, string? body,
        string? authorization, CancellationToken cancellationToken)
    {
        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/xml");
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    /// <summary>读取Response并返回结果。</summary>
    private static async Task<XDocument> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new CameraUnavailableException($"摄像头 ISAPI 服务返回 HTTP {(int)response.StatusCode}。");
        try
        {
            // stream：异步操作返回的 流式读取或写入的资源。
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            // reader：保存reader值。
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            });
            // document：异步操作返回的 已解析的结构化文档。
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
            if (document.Root?.Name.LocalName == "ResponseStatus")
            {
                // code：保存code值。
                var code = document.Root.Elements().FirstOrDefault(item => item.Name.LocalName == "statusCode")?.Value;
                if (code is not ("0" or "1"))
                    throw new CameraUnavailableException($"摄像头拒绝了 ISAPI PTZ 请求（状态 {code ?? "未知"}）。");
            }
            // document：已解析的结构化文档。
            return document;
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (XmlException error)
        {
            throw new CameraUnavailableException("摄像头 ISAPI 服务返回了无效响应。", error);
        }
    }

    /// <summary>判断是否满足Has Movement Range条件。</summary>
    private static bool HasMovementRange(XElement range)
    {
        // min：保存min值。
        var min = range.Attribute("min")?.Value ?? range.Elements().FirstOrDefault(e => e.Name.LocalName == "Min")?.Value;
        // max：保存max值。
        var max = range.Attribute("max")?.Value ?? range.Elements().FirstOrDefault(e => e.Name.LocalName == "Max")?.Value;
        return double.TryParse(min, NumberStyles.Float, CultureInfo.InvariantCulture, out var minimum) &&
            double.TryParse(max, NumberStyles.Float, CultureInfo.InvariantCulture, out var maximum) &&
            (minimum < 0 || maximum > 0) && minimum < maximum;
    }

    /// <summary>执行Endpoint的具体处理。</summary>
    private static Uri Endpoint(string host, int channel, string operation) =>
        new UriBuilder(Uri.UriSchemeHttp, host, 80, $"/ISAPI/PTZCtrl/channels/{channel}/{operation}").Uri;

    /// <summary>释放Dispose。</summary>
    public void Dispose() => _http.Dispose();

    /// <summary>表示Motion State相关的数据和职责。</summary>
    private sealed class MotionState
    {
        /// <summary>获取或设置Gate的当前值。</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>获取或设置StopTimer的当前值。</summary>
        public CancellationTokenSource? StopTimer { get; set; }
    }
}
