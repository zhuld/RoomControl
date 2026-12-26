using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Integrations;

/// <summary>通过 MediaMTX 控制 API 管理每个教室的按需 RTSP 输入路径。</summary>
public sealed class MediaMtxClient(
    HttpClient http,
    IConfiguration configuration,
    IHttpClientFactory? httpClientFactory = null)
{
    /// <summary>保存所属实例的api Url状态。</summary>
    private readonly string _apiUrl = MediaMtxConfiguration.GetApiUrl(configuration);
    /// <summary>保存所属实例的web Rtc Url状态。</summary>
    private readonly string? _webRtcUrl =
        configuration["Camera:MediaMtxWebRtcUrl"]?.Trim().TrimEnd('/');

    /// <summary>判断是否满足Is Available条件。</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        // timeout：等待操作结果的超时期限。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        // healthClient：health Client远程通信客户端。
        using var healthClient = httpClientFactory?.CreateClient("MediaMtxHealth");
        try
        {
            // response：异步操作返回的 远端或方法返回的响应对象。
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

    /// <summary>获取Version。</summary>
    public async Task<string> GetVersionAsync(CancellationToken cancellationToken)
    {
        // timeout：等待操作结果的超时期限。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        // healthClient：health Client远程通信客户端。
        using var healthClient = httpClientFactory?.CreateClient("MediaMtxHealth");
        try
        {
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await (healthClient ?? http).GetAsync($"{_apiUrl}/v3/info", timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new CameraUnavailableException($"MediaMTX 版本查询失败（HTTP {(int)response.StatusCode}）。");
            }

            // info：保存info值。
            var info = await response.Content.ReadFromJsonAsync<MediaMtxInfo>(timeout.Token);
            return !string.IsNullOrWhiteSpace(info?.Version)
                ? info.Version
                : throw new CameraUnavailableException("MediaMTX 未返回有效版本号。");
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接 MediaMTX 控制 API。", error);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("MediaMTX 版本查询超时。", error);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (JsonException error)
        {
            throw new CameraUnavailableException("MediaMTX 版本响应无效。", error);
        }
    }

    /// <summary>表示Media Mtx Info相关的数据和职责。</summary>
    /// <summary>执行Media Mtx Info的具体处理。</summary>
    private sealed record MediaMtxInfo(string? Version);

    /// <summary>设置Path。</summary>
    public async Task SetPathAsync(
        Guid roomId,
        string rtspUrl,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        // path：文件或资源的完整路径。
        var path = Uri.EscapeDataString(PathName(roomId));
        // pathUrl：path Url资源地址。
        var pathUrl = $"{_apiUrl}/v3/config/paths/get/{path}";
        // current：保存current值。
        using var current = await SendAsync(HttpMethod.Get, pathUrl, null, cancellationToken);
        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(current, "读取");
        }
        // method：保存method值。
        var method = current.StatusCode == HttpStatusCode.NotFound ? HttpMethod.Post : HttpMethod.Patch;
        // operation：保存operation值。
        var operation = method == HttpMethod.Post ? "add" : "patch";
        // configUrl：config Url资源地址。
        var configUrl = $"{_apiUrl}/v3/config/paths/{operation}/{path}";
        // source：保存source值。
        var source = AddCredentials(rtspUrl, username, password);
        // body：保存body值。
        object body = method == HttpMethod.Post
            ? new { source, sourceOnDemand = true, rtspTransport = "tcp" }
            : new { source, rtspTransport = "tcp" };
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(
            method,
            configUrl,
            body,
            cancellationToken);
        EnsureSuccess(response, "更新");
    }

    /// <summary>执行移除Path处理。</summary>
    public async Task RemovePathAsync(Guid roomId, CancellationToken cancellationToken)
    {
        // path：文件或资源的完整路径。
        var path = Uri.EscapeDataString(PathName(roomId));
        // url：解析后的完整资源地址。
        var url = $"{_apiUrl}/v3/config/paths/delete/{path}";
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(HttpMethod.Delete, url, null, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(response, "移除");
        }
    }

    /// <summary>设置Recording。</summary>
    public async Task SetRecordingAsync(
        Guid roomId,
        string rtspUrl,
        string username,
        string password,
        string recordPath,
        bool recording,
        CancellationToken cancellationToken)
    {
        // path：文件或资源的完整路径。
        var path = Uri.EscapeDataString(PathName(roomId));
        // pathUrl：path Url资源地址。
        var pathUrl = $"{_apiUrl}/v3/config/paths/get/{path}";
        // current：保存current值。
        using var current = await SendAsync(HttpMethod.Get, pathUrl, null, cancellationToken);
        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(current, "读取");
        }
        // method：保存method值。
        var method = current.StatusCode == HttpStatusCode.NotFound ? HttpMethod.Post : HttpMethod.Patch;
        // operation：保存operation值。
        var operation = method == HttpMethod.Post ? "add" : "patch";
        // configUrl：config Url资源地址。
        var configUrl = $"{_apiUrl}/v3/config/paths/{operation}/{path}";
        // source：保存source值。
        var source = AddCredentials(rtspUrl, username, password);
        // normalizedPath：normalized Path文件或目录路径。
        var normalizedPath = recordPath.Replace('\\', '/');
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(
            method,
            configUrl,
            new
            {
                source,
                sourceOnDemand = !recording,
                rtspTransport = "tcp",
                record = recording,
                recordPath = normalizedPath,
                recordFormat = "fmp4",
                recordSegmentDuration = "1h",
                recordPartDuration = "1s"
            },
            cancellationToken);
        EnsureSuccess(response, "配置录像");
    }

    /// <summary>判断是否满足Is Recording条件。</summary>
    public async Task<bool> IsRecordingAsync(Guid roomId, string sessionDirectory, CancellationToken cancellationToken)
    {
        // path：文件或资源的完整路径。
        var path = Uri.EscapeDataString(PathName(roomId));
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(
            HttpMethod.Get, $"{_apiUrl}/v3/config/paths/get/{path}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        EnsureSuccess(response, "读取");

        try
        {
            // config：异步操作返回的 当前配置信息。
            var config = await response.Content.ReadFromJsonAsync<RecordingPathConfig>(cancellationToken);
            if (config?.Record is null || config.RecordPath is null)
                throw new CameraUnavailableException("MediaMTX 返回的录像配置无效。");
            // directory：本次使用的目录。
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory))
                .Replace('\\', '/') + "/%path/";
            // comparison：保存comparison值。
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return config.Record.Value && config.RecordPath.Replace('\\', '/').StartsWith(directory, comparison);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (JsonException error)
        {
            throw new CameraUnavailableException("MediaMTX 返回的录像配置无效。", error);
        }
    }

    /// <summary>表示Recording Path Config相关的数据和职责。</summary>
    /// <summary>执行Recording Path Config的具体处理。</summary>
    private sealed record RecordingPathConfig(bool? Record, string? RecordPath);

    /// <summary>执行停止Recording处理。</summary>
    public async Task<bool> StopRecordingAsync(Guid roomId, CancellationToken cancellationToken)
    {
        // path：文件或资源的完整路径。
        var path = Uri.EscapeDataString(PathName(roomId));
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await SendAsync(
            HttpMethod.Patch,
            $"{_apiUrl}/v3/config/paths/patch/{path}",
            new { record = false, sourceOnDemand = true },
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        EnsureSuccess(response, "停止录像");
        return true;
    }

    /// <summary>获取Web Rtc Url。</summary>
    public string GetWebRtcUrl(Guid roomId, HttpRequest request)
    {
        // baseUrl：base Url资源地址。
        var baseUrl = _webRtcUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            // scheme：保存scheme值。
            var scheme = request.IsHttps ? "https" : "http";
            // host：目标主机名或 IP 地址。
            var host = request.Host.Host;
            if (string.IsNullOrWhiteSpace(host))
            {
                throw new InvalidOperationException("无法从当前请求推导 MediaMTX WebRTC 地址，请配置 Camera:MediaMtxWebRtcUrl。");
            }
            baseUrl = $"{scheme}://{host}:8889";
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme is not ("http" or "https") ||
            baseUri.Query.Length > 0 ||
            baseUri.Fragment.Length > 0)
        {
            throw new InvalidOperationException("Camera:MediaMtxWebRtcUrl 必须是有效的 HTTP 或 HTTPS 基础地址。");
        }
        return $"{baseUrl}/{PathName(roomId)}";
    }

    /// <summary>执行Path Name的具体处理。</summary>
    public static string PathName(Guid roomId) => $"room-{roomId:N}";

    /// <summary>执行添加Credentials处理。</summary>
    private static string AddCredentials(string rtspUrl, string username, string password)
    {
        if (username.Length == 0 && password.Length == 0)
        {
            // rtspUrl：rtsp Url资源地址。
            return rtspUrl;
        }

        // uri：新创建的 用于请求或匹配的 URI。
        var uri = new UriBuilder(rtspUrl)
        {
            UserName = Uri.EscapeDataString(username),
            Password = Uri.EscapeDataString(password)
        };
        return uri.Uri.AbsoluteUri;
    }

    /// <summary>发送Send并处理远端响应。</summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        object? body,
        CancellationToken cancellationToken)
    {
        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("MediaMTX 控制 API 响应超时。", error);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException("无法连接 MediaMTX 控制 API，请检查服务状态与地址配置。", error);
        }
    }

    /// <summary>执行Ensure Success的具体处理。</summary>
    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new CameraUnavailableException(
                $"MediaMTX {operation}摄像头流配置失败（HTTP {(int)response.StatusCode}）。");
        }
    }
}
