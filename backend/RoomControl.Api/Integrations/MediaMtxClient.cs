using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using RoomControl.Api.Models;

namespace RoomControl.Api.Integrations;

/// <summary>通过 MediaMTX 控制 API 管理每个教室的按需 RTSP 输入路径。</summary>
public sealed class MediaMtxClient(
    HttpClient http,
    IConfiguration configuration,
    IHttpClientFactory? httpClientFactory = null)
{
    /// <summary>WHEP SDP answer 最大字符数，防止异常或恶意上游响应占用过多内存。</summary>
    private const int MaxSdpResponseChars = 2 * 1024 * 1024;
    /// <summary>MediaMTX 错误响应体最多读取并回传的字符数。</summary>
    private const int MaxErrorResponseChars = 64 * 1024;
    /// <summary>未配置 WebRTC 基础地址时只连接本机 MediaMTX，不信任客户端 Host 头。</summary>
    private const string DefaultWebRtcUrl = "http://127.0.0.1:8889";
    /// <summary>MediaMTX Control API 基础地址（来自 <c>Camera:MediaMtxApiUrl</c>，已去除末尾斜杠）。</summary>
    private readonly string _apiUrl = MediaMtxConfiguration.GetApiUrl(configuration);
    /// <summary>可选的外部 WebRTC 基础地址（<c>Camera:MediaMtxWebRtcUrl</c>），未配置时使用本机回环地址。</summary>
    private readonly string? _webRtcUrl =
        configuration["Camera:MediaMtxWebRtcUrl"]?.Trim().TrimEnd('/');

    /// <summary>通过 1 秒超时的 <c>/v3/paths/list</c> 请求探测 MediaMTX 控制 API 是否可用。</summary>
    /// <returns>控制 API 返回成功状态码时为 <c>true</c>；网络错误或超时返回 <c>false</c>；调用方主动取消时抛出 <see cref="OperationCanceledException"/>。</returns>
    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        // 优先使用专门配置了短连接超时的命名客户端，未注入工厂时退回共享客户端。
        using var healthClient = httpClientFactory?.CreateClient("MediaMtxHealth");
        try
        {
            using var response = await (healthClient ?? http).GetAsync($"{_apiUrl}/v3/paths/list", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>查询 MediaMTX 版本号（<c>/v3/info</c>，1 秒超时）。</summary>
    /// <exception cref="CameraUnavailableException">HTTP 失败、连接失败、超时或响应缺少有效版本号。</exception>
    public async Task<string> GetVersionAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        using var healthClient = httpClientFactory?.CreateClient("MediaMtxHealth");
        try
        {
            using var response = await (healthClient ?? http).GetAsync($"{_apiUrl}/v3/info", timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new CameraUnavailableException($"MediaMTX 版本查询失败（HTTP {(int)response.StatusCode}）。");
            }

            var info = await response.Content.ReadFromJsonAsync<MediaMtxInfo>(timeout.Token);
            return !string.IsNullOrWhiteSpace(info?.Version)
                ? info.Version
                : throw new CameraUnavailableException("MediaMTX 未返回有效版本号。");
        }
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接 MediaMTX 控制 API。", error);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("MediaMTX 版本查询超时。", error);
        }
        catch (JsonException error)
        {
            throw new CameraUnavailableException("MediaMTX 版本响应无效。", error);
        }
    }

    /// <summary>MediaMTX <c>/v3/info</c> 响应中仅需的版本字段。</summary>
    private sealed record MediaMtxInfo(string? Version);

    /// <summary>创建或更新教室（或指定摄像头）对应的 MediaMTX 路径，并把 RTSP 地址与凭据写入路径配置。</summary>
    /// <remarks>路径不存在时以 POST add 创建（按需拉流、TCP 传输）；已存在时以 PATCH patch 更新源地址与传输方式。</remarks>
    /// <exception cref="CameraUnavailableException">MediaMTX 返回非成功状态或不可达/超时。</exception>
    public async Task SetPathAsync(
        Guid roomId,
        string rtspUrl,
        string username,
        string password,
        CancellationToken cancellationToken,
        Guid? cameraId = null)
    {
        var path = Uri.EscapeDataString(PathName(roomId, cameraId));
        var pathUrl = $"{_apiUrl}/v3/config/paths/get/{path}";
        using var current = await SendAsync(HttpMethod.Get, pathUrl, null, cancellationToken);
        // 先读取现有路径以便决定新增还是更新；404 表示尚无该路径。
        PathConfigState? existing = null;
        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(current, "读取");
            existing = await TryReadPathConfigAsync(current, cancellationToken);
        }
        var source = AddCredentials(rtspUrl, username, password);
        // 配置已一致时不重复 PATCH，避免观看期间重建路径断开其他 WebRTC 会话。
        if (existing is not null &&
            string.Equals(existing.Source, source, StringComparison.Ordinal) &&
            string.Equals(existing.RtspTransport, "tcp", StringComparison.OrdinalIgnoreCase) &&
            existing.SourceOnDemand == true)
        {
            return;
        }
        var method = current.StatusCode == HttpStatusCode.NotFound ? HttpMethod.Post : HttpMethod.Patch;
        var operation = method == HttpMethod.Post ? "add" : "patch";
        var configUrl = $"{_apiUrl}/v3/config/paths/{operation}/{path}";
        // 新建时显式开启按需拉流；更新时保留已有的按需/常驻设置。
        object body = method == HttpMethod.Post
            ? new { source, sourceOnDemand = true, rtspTransport = "tcp" }
            : new { source, rtspTransport = "tcp" };
        using var response = await SendAsync(
            method,
            configUrl,
            body,
            cancellationToken);
        EnsureSuccess(response, "更新");
    }

    /// <summary>删除教室（或指定摄像头）在 MediaMTX 中的路径配置；路径本就不存在（404）时视为成功。</summary>
    public async Task RemovePathAsync(Guid roomId, CancellationToken cancellationToken, Guid? cameraId = null)
    {
        var path = Uri.EscapeDataString(PathName(roomId, cameraId));
        var url = $"{_apiUrl}/v3/config/paths/delete/{path}";
        using var response = await SendAsync(HttpMethod.Delete, url, null, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(response, "移除");
        }
    }

    /// <summary>创建或更新独立的录像路径并开启录像。</summary>
    /// <param name="recordPath">录像根目录，传给 MediaMTX 前会统一为斜杠分隔。</param>
    /// <param name="cameraId">录像源摄像头；为空时使用教室传统预览路径。</param>
    /// <remarks>
    /// 录像使用独立路径 <c>recording-{房间Id}</c>，源为 MediaMTX 本机回环 RTSP 中转的预览路径。
    /// 这样开始/停止录像不会修改预览路径配置，MediaMTX 不会重建正在播放的路径并断开 WebRTC 会话。
    /// 录像格式固定为 fmp4，分段 1 小时、分片 1 秒；录像路径不存在时先创建再配置。
    /// </remarks>
    public async Task SetRecordingAsync(
        Guid roomId,
        string recordPath,
        string relayToken,
        CancellationToken cancellationToken,
        Guid? cameraId = null)
    {
        if (string.IsNullOrWhiteSpace(relayToken))
        {
            throw new ArgumentException("缺少录像中转读取令牌。", nameof(relayToken));
        }
        var path = Uri.EscapeDataString(RecordingPathName(roomId));
        var pathUrl = $"{_apiUrl}/v3/config/paths/get/{path}";
        using var current = await SendAsync(HttpMethod.Get, pathUrl, null, cancellationToken);
        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(current, "读取");
        }
        var method = current.StatusCode == HttpStatusCode.NotFound ? HttpMethod.Post : HttpMethod.Patch;
        var operation = method == HttpMethod.Post ? "add" : "patch";
        var configUrl = $"{_apiUrl}/v3/config/paths/{operation}/{path}";
        // 经 MediaMTX 本机回环 RTSP 中转读取预览路径，避免为录制再向摄像头建立第二条连接；
        // 查询串携带按教室绑定的中转令牌，鉴权回调不再仅凭回环来源放行。
        var source = $"rtsp://127.0.0.1:8554/{PathName(roomId, cameraId)}?roomControlRelayToken={Uri.EscapeDataString(relayToken)}";
        var normalizedPath = recordPath.Replace('\\', '/');
        using var response = await SendAsync(
            method,
            configUrl,
            new
            {
                source,
                sourceOnDemand = false,
                rtspTransport = "tcp",
                record = true,
                recordPath = normalizedPath,
                recordFormat = "fmp4",
                recordSegmentDuration = "1h",
                recordPartDuration = "1s"
            },
            cancellationToken);
        EnsureSuccess(response, "配置录像");
    }

    /// <summary>判断教室独立录像路径当前是否已开启录像，且录像目录位于指定会话目录下。</summary>
    /// <param name="sessionDirectory">当前媒体存储的会话根目录。</param>
    /// <returns>录像路径存在、已开启录像且 <c>recordPath</c> 匹配 <c>{sessionDirectory}/%path/</c> 前缀时为 <c>true</c>；路径不存在时为 <c>false</c>。</returns>
    /// <remarks>Windows 文件系统不区分大小写，其他平台使用区分大小写比较；配置字段缺失或 JSON 无效时抛出 <see cref="CameraUnavailableException"/>。</remarks>
    public async Task<bool> IsRecordingAsync(Guid roomId, string sessionDirectory, CancellationToken cancellationToken)
    {
        var path = Uri.EscapeDataString(RecordingPathName(roomId));
        using var response = await SendAsync(
            HttpMethod.Get, $"{_apiUrl}/v3/config/paths/get/{path}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        EnsureSuccess(response, "读取");

        try
        {
            var config = await response.Content.ReadFromJsonAsync<RecordingPathConfig>(cancellationToken);
            if (config?.Record is null || config.RecordPath is null)
                throw new CameraUnavailableException("MediaMTX 返回的录像配置无效。");
            // MediaMTX 的 %path 占位符会替换为 recording-{id}，因此期望路径以 sessionDirectory/%path/ 开头。
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory))
                .Replace('\\', '/') + "/%path/";
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return config.Record.Value && config.RecordPath.Replace('\\', '/').StartsWith(directory, comparison);
        }
        catch (JsonException error)
        {
            throw new CameraUnavailableException("MediaMTX 返回的录像配置无效。", error);
        }
    }

    /// <summary>MediaMTX 路径配置响应中用于判断录像状态的字段。</summary>
    private sealed record RecordingPathConfig(bool? Record, string? RecordPath);

    /// <summary>删除教室的独立录像路径以停止录像并释放其 RTSP 中转读取。</summary>
    /// <returns>录像路径存在且删除成功时为 <c>true</c>；路径不存在（404）时为 <c>false</c>。</returns>
    /// <remarks>只删除 <c>recording-{房间Id}</c>，不会影响正在播放的预览路径。</remarks>
    public async Task<bool> StopRecordingAsync(Guid roomId, CancellationToken cancellationToken)
    {
        var path = Uri.EscapeDataString(RecordingPathName(roomId));
        using var response = await SendAsync(
            HttpMethod.Delete,
            $"{_apiUrl}/v3/config/paths/delete/{path}",
            null,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        EnsureSuccess(response, "停止录像");
        return true;
    }

    /// <summary>
    /// 调用 MediaMTX 的同路径 WHEP 接口创建 WebRTC 播放会话。
    /// 请求由服务端发起，播放令牌随查询串交给 MediaMTX 鉴权回调，不暴露给浏览器。
    /// </summary>
    /// <remarks>非成功状态码与错误响应体原样返回给调用方做中文映射；网络错误与超时抛 <see cref="CameraUnavailableException"/>。</remarks>
    public async Task<MediaMtxWhepResult> CreateWhepSessionAsync(
        Guid roomId,
        string offerSdp,
        string playbackToken,
        CancellationToken cancellationToken,
        Guid? cameraId = null)
    {
        var baseUrl = GetWebRtcUrl(roomId, cameraId);
        var whepUri = new Uri($"{baseUrl}/whep?roomControlToken={Uri.EscapeDataString(playbackToken)}");
        using var message = new HttpRequestMessage(HttpMethod.Post, whepUri)
        {
            Content = new StringContent(offerSdp, Encoding.UTF8, "application/sdp")
        };
        using var response = await SendCoreAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await ReadLimitedStringAsync(
                response.Content, MaxErrorResponseChars, throwOnExceed: false, cancellationToken);
            return new MediaMtxWhepResult(response.StatusCode, null, null, errorBody);
        }

        var answerSdp = await ReadLimitedStringAsync(
            response.Content, MaxSdpResponseChars, throwOnExceed: true, cancellationToken);
        Uri? sessionUrl = null;
        if (response.Headers.Location is { } location)
        {
            var resolved = location.IsAbsoluteUri
                ? location
                : new Uri(message.RequestUri!, location);
            // 只接受与 WHEP 上游同源的会话地址，防止恶意 Location 诱导后续 DELETE 访问任意目标。
            if (resolved.UserInfo.Length == 0 &&
                resolved.Fragment.Length == 0 &&
                IsSameOrigin(resolved, whepUri))
            {
                sessionUrl = resolved;
            }
        }

        return new MediaMtxWhepResult(response.StatusCode, answerSdp, sessionUrl, null);
    }

    /// <summary>关闭 MediaMTX 中对应的 WHEP 会话；上游错误仅返回给调用方记录日志，不影响本地资源释放。</summary>
    public async Task<bool> CloseWhepSessionAsync(Uri sessionUrl, CancellationToken cancellationToken)
    {
        if (sessionUrl.Scheme is not ("http" or "https") ||
            sessionUrl.UserInfo.Length > 0 ||
            sessionUrl.Fragment.Length > 0 ||
            !IsAllowedMediaMtxTarget(sessionUrl))
        {
            return false;
        }

        using var message = new HttpRequestMessage(HttpMethod.Delete, sessionUrl);
        using var response = await SendCoreAsync(message, cancellationToken);
        return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
    }

    /// <summary>生成服务端访问该教室（或指定摄像头）WHEP 上游的基础地址（含路径名）。</summary>
    /// <remarks>
    /// 优先使用 <c>Camera:MediaMtxWebRtcUrl</c>；未配置时固定连接本机回环 <c>http://127.0.0.1:8889</c>，
    /// 不使用客户端可控的 Host / X-Forwarded-Host 头推导上游地址。基础地址必须是 http/https 且不含查询串或片段。
    /// </remarks>
    /// <exception cref="InvalidOperationException">配置的 WebRTC 基础地址不合法。</exception>
    public string GetWebRtcUrl(Guid roomId, Guid? cameraId = null) =>
        $"{ResolveWebRtcBaseUri().GetLeftPart(UriPartial.Authority)}/{PathName(roomId, cameraId)}";

    /// <summary>解析并校验配置的 WebRTC 基础地址；未配置时返回本机回环地址。</summary>
    private Uri ResolveWebRtcBaseUri()
    {
        var baseUrl = string.IsNullOrWhiteSpace(_webRtcUrl) ? DefaultWebRtcUrl : _webRtcUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme is not ("http" or "https") ||
            baseUri.UserInfo.Length > 0 ||
            baseUri.Query.Length > 0 ||
            baseUri.Fragment.Length > 0 ||
            baseUri.AbsolutePath is not ("/" or ""))
        {
            throw new InvalidOperationException("Camera:MediaMtxWebRtcUrl 必须是有效的 HTTP 或 HTTPS 基础地址。");
        }

        return new Uri($"{baseUri.Scheme}://{baseUri.Authority}");
    }

    /// <summary>判断会话地址是否属于配置的 MediaMTX WebRTC 上游，回退模式下仅允许本机回环。</summary>
    private bool IsAllowedMediaMtxTarget(Uri target)
    {
        Uri allowed;
        try
        {
            allowed = ResolveWebRtcBaseUri();
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        return IsSameOrigin(target, allowed);
    }

    /// <summary>比较两个 URI 的协议、主机与端口是否完全一致。</summary>
    private static bool IsSameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        left.Port == right.Port;

    /// <summary>读取有限长度的响应正文；超长时按调用方要求截断或抛可预期异常。</summary>
    private static async Task<string> ReadLimitedStringAsync(
        HttpContent content,
        int maxChars,
        bool throwOnExceed,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(
            stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
        var buffer = new char[maxChars + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken);
            if (count == 0)
            {
                break;
            }
            read += count;
        }

        if (read > maxChars)
        {
            if (throwOnExceed)
            {
                throw new CameraUnavailableException("MediaMTX 返回的播放响应内容过大。");
            }
            read = maxChars;
        }

        return new string(buffer, 0, read);
    }

    /// <summary>读取 MediaMTX 路径配置快照，用于判断现有路径是否已与目标配置一致。</summary>
    private static async Task<PathConfigState?> TryReadPathConfigAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            if (response.Content.Headers.ContentLength == 0)
            {
                return null;
            }
            return await response.Content.ReadFromJsonAsync<PathConfigState>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>MediaMTX 路径配置中参与幂等比较的字段。</summary>
    private sealed record PathConfigState(string? Source, string? RtspTransport, bool? SourceOnDemand);

    /// <summary>返回教室在 MediaMTX 中使用的稳定预览路径名 <c>room-{Guid:N}</c>，同时用于鉴权请求中的 path 字段。</summary>
    public static string PathName(Guid roomId) => $"room-{roomId:N}";

    /// <summary>返回指定摄像头在 MediaMTX 中的预览路径名；未指定摄像头时沿用教室级传统路径。</summary>
    public static string PathName(Guid roomId, Guid? cameraId) =>
        cameraId is { } id && id != Guid.Empty
            ? $"room-{roomId:N}-camera-{id:N}"
            : PathName(roomId);

    /// <summary>返回教室在 MediaMTX 中使用的独立录像路径名 <c>recording-{Guid:N}</c>，与预览路径分离。</summary>
    public static string RecordingPathName(Guid roomId) => $"recording-{roomId:N}";

    /// <summary>把摄像头账号密码以 URL 编码形式嵌入 RTSP 地址；两者均为空时原样返回。</summary>
    private static string AddCredentials(string rtspUrl, string username, string password)
    {
        if (username.Length == 0 && password.Length == 0)
        {
            return rtspUrl;
        }

        var uri = new UriBuilder(rtspUrl)
        {
            UserName = Uri.EscapeDataString(username),
            Password = Uri.EscapeDataString(password)
        };
        return uri.Uri.AbsoluteUri;
    }

    /// <summary>向 MediaMTX 控制 API 发送 JSON 请求，并把超时与连接失败统一转换为 <see cref="CameraUnavailableException"/>。</summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await SendCoreAsync(request, cancellationToken);
    }

    /// <summary>发送 HTTP 请求并统一转换网络与超时异常；成功与非成功状态码都原样返回。</summary>
    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("MediaMTX 控制 API 响应超时。", error);
        }
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接 MediaMTX 控制 API，请检查服务状态与地址配置。", error);
        }
    }

    /// <summary>要求响应为 2xx，否则抛出带操作名称与状态码的 <see cref="CameraUnavailableException"/>。</summary>
    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new CameraUnavailableException(
                $"MediaMTX {operation}摄像头流配置失败（HTTP {(int)response.StatusCode}）。");
        }
    }
}

/// <summary>MediaMTX WHEP 创建会话的原始结果；成功时包含应答 SDP 与上游会话地址，失败时包含状态码与错误正文。</summary>
public sealed record MediaMtxWhepResult(
    HttpStatusCode StatusCode,
    string? AnswerSdp,
    Uri? SessionUrl,
    string? ErrorBody);
