using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Integrations;

/// <summary>通过海康 ISAPI 检测和控制摄像头云台。</summary>
public sealed class IsapiPtzClient : IDisposable
{
    /// <summary>单次 ISAPI 请求（含认证重试）的总超时时间。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    /// <summary>禁用自动跳转、带 5 秒连接超时的 HTTP 客户端。</summary>
    private readonly HttpClient _http;
    /// <summary>记录自动停止失败等非致命错误的日志器。</summary>
    private readonly ILogger<IsapiPtzClient> _logger;
    /// <summary>是否通过显式兼容配置允许明文 HTTP PTZ 控制。</summary>
    private readonly bool _allowInsecureHttp;
    /// <summary>连续移动后自动发送停止指令的延迟；测试可缩短该值。</summary>
    private readonly TimeSpan _stopDelay;
    /// <summary>按“主机+通道”保存运动互斥锁与自动停止定时器。</summary>
    private readonly ConcurrentDictionary<string, MotionState> _motions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>创建默认实例：使用不自动跳转、连接超时 5 秒的 HTTP 处理器，并在移动 5 秒后自动停止。</summary>
    public IsapiPtzClient(ILogger<IsapiPtzClient> logger, IConfiguration configuration)
        : this(CameraNetworkPolicy.CreateHttpHandler(TimeSpan.FromSeconds(5)),
            logger, TimeSpan.FromSeconds(5),
            CameraNetworkPolicy.AllowsInsecurePtzHttp(configuration))
    {
    }

    /// <summary>创建可注入处理器与自动停止延迟的实例，供测试替换网络与时间参数。</summary>
    internal IsapiPtzClient(
        HttpMessageHandler handler,
        ILogger<IsapiPtzClient> logger,
        TimeSpan stopDelay,
        bool allowInsecureHttp = false)
    {
        // 不用 HttpClient.Timeout，改由每个请求的 CancellationTokenSource 统一控制超时。
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024
        };
        _logger = logger;
        _stopDelay = stopDelay;
        _allowInsecureHttp = allowInsecureHttp;
    }

    /// <summary>查询摄像头是否公开了可用的 ISAPI PTZ 能力。</summary>
    /// <returns>能力接口返回 404/405/501，或响应中不存在带有效移动范围的连续云台/变焦能力时为 <c>false</c>。</returns>
    /// <exception cref="CameraUnavailableException">能力响应不是有效的 PTZ 能力 XML，或摄像头不可达/认证失败。</exception>
    public async Task<bool> SupportsPtzAsync(string host, int channel, string username, string password,
        CancellationToken cancellationToken)
    {
        var uri = Endpoint(host, channel, "capabilities");
        using var response = await SendAsync(uri, HttpMethod.Get, null, username, password, cancellationToken);
        // 部分海康设备不提供 capabilities 接口，按不支持而非故障处理。
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return false;
        }
        var document = await ReadResponseAsync(response, cancellationToken);
        var root = document.Root;
        // 兼容海康固件中 PTZChanelCap 的拼写差异。
        if (root?.Name.LocalName is not ("PTZChanelCap" or "PTZChannelCap"))
        {
            throw new CameraUnavailableException("摄像头 ISAPI PTZ 能力响应无效。");
        }
        return root.Elements().Any(element =>
            element.Name.LocalName is "ContinuousPanTiltSpace" or "ContinuousZoomSpace" &&
            element.Descendants().Any(range => range.Name.LocalName is "XRange" or "YRange" or "ZRange" &&
                HasMovementRange(range)));
    }

    /// <summary>向指定通道发送 ISAPI 连续移动或停止指令。</summary>
    /// <param name="moving">为 <c>true</c> 时按方向移动并预约自动停止；为 <c>false</c> 时立即发送零速度停止。</param>
    /// <remarks>同一主机与通道的操作通过信号量串行化，新的移动会取消并替换尚未触发的自动停止计时器。</remarks>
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
                // 后台自动停止不阻塞当前移动请求，失败只记录警告。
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
    /// <param name="presetId">预置位编号，仅支持 1–6。</param>
    /// <param name="save">为 <c>true</c> 时保存当前位置；为 <c>false</c> 时转到该预置位。</param>
    /// <remarks>保存或调用预置位前会先停止正在进行的连续移动，避免记录到移动中的位置。</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="presetId"/> 不在 1–6 之间。</exception>
    public async Task PresetAsync(string host, int channel, string username, string password, string roomName,
        int presetId, bool save, CancellationToken cancellationToken)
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
            // 保存时 PUT presets/{id} 并携带预置位名称；调用时 PUT presets/{id}/goto 且无请求体。
            var body = save
                ? new XElement("PTZPreset", new XElement("enabled", true), new XElement("id", presetId),
                    new XElement("presetName", PresetName(roomName, presetId))).ToString(SaveOptions.DisableFormatting)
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

    /// <summary>按教室名称和预置位编号生成设备端预置位名称。</summary>
    internal static string PresetName(string roomName, int presetId) =>
        $"{roomName.Trim()} {presetId}";

    /// <summary>连续移动开始后延迟发送停止指令，防止前端停止事件丢失导致云台持续转动。</summary>
    private async Task StopAfterDelayAsync(MotionState state, CancellationTokenSource timer,
        string host, int channel, string username, string password)
    {
        try
        {
            await Task.Delay(_stopDelay, timer.Token);
            await state.Gate.WaitAsync(timer.Token);
            try
            {
                // 等待锁期间若已有新的移动替换了计时器，则本次停止作废。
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
            // 被新的移动或手动停止取消属于正常流程。
        }
        finally
        {
            timer.Dispose();
        }
    }

    /// <summary>把方向映射为 ISAPI 的 pan/tilt/zoom 速度（±50 或 0）并通过 continuous 接口下发。</summary>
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

    /// <summary>发送 ISAPI 请求；首次收到 401 且配置了用户名时按挑战自动重试一次认证，并把超时与连接失败映射为 <see cref="CameraUnavailableException"/>。</summary>
    private async Task<HttpResponseMessage> SendAsync(Uri uri, HttpMethod method, string? body,
        string username, string password, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            var response = await SendRequestAsync(uri, method, body, null, timeout.Token);
            if (response.StatusCode != HttpStatusCode.Unauthorized || username.Length == 0) return response;

            // 优先使用 Digest；设备只返回 Basic 时再回退。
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
            // 仅当调用方未主动取消时才视为请求超时。
            throw new CameraUnavailableException("摄像头 ISAPI PTZ 请求超时。", error);
        }
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接摄像头 ISAPI 服务。", error);
        }
    }

    /// <summary>构造并发送单次 HTTP 请求；请求体存在时以 XML（UTF-8）发送，不跟随重定向。</summary>
    private async Task<HttpResponseMessage> SendRequestAsync(Uri uri, HttpMethod method, string? body,
        string? authorization, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/xml");
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    /// <summary>校验 HTTP 状态并解析 XML 响应；禁止 DTD 与外部解析，限制文档最多 1 MiB，同时检查海康 ResponseStatus 状态码。</summary>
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
            // 海康在 HTTP 200 的 ResponseStatus 中返回业务状态，0/1 表示成功。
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

    /// <summary>判断能力响应中的范围节点是否声明了非零且下限小于上限的移动区间（兼容属性与子元素两种写法）。</summary>
    private static bool HasMovementRange(XElement range)
    {
        var min = range.Attribute("min")?.Value ?? range.Elements().FirstOrDefault(e => e.Name.LocalName == "Min")?.Value;
        var max = range.Attribute("max")?.Value ?? range.Elements().FirstOrDefault(e => e.Name.LocalName == "Max")?.Value;
        return double.TryParse(min, NumberStyles.Float, CultureInfo.InvariantCulture, out var minimum) &&
            double.TryParse(max, NumberStyles.Float, CultureInfo.InvariantCulture, out var maximum) &&
            (minimum < 0 || maximum > 0) && minimum < maximum;
    }

    /// <summary>构造海康 ISAPI PTZ 接口地址；默认 HTTPS 443，兼容模式才使用 HTTP 80。</summary>
    private Uri Endpoint(string host, int channel, string operation) =>
        new UriBuilder(
            _allowInsecureHttp ? Uri.UriSchemeHttp : Uri.UriSchemeHttps,
            host,
            _allowInsecureHttp ? 80 : 443,
            $"/ISAPI/PTZCtrl/channels/{channel}/{operation}").Uri;

    /// <summary>释放底层 HTTP 客户端。</summary>
    public void Dispose() => _http.Dispose();

    /// <summary>单个摄像头通道的运动互斥锁与自动停止计时器。</summary>
    private sealed class MotionState
    {
        /// <summary>串行化同一摄像头通道上的移动、预置位与自动停止请求。</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>当前连续移动对应的自动停止计时器；无移动或停止后为 <c>null</c>。</summary>
        public CancellationTokenSource? StopTimer { get; set; }
    }
}
