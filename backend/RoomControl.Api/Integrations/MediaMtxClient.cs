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
    private readonly string _apiUrl =
        (configuration["Camera:MediaMtxApiUrl"] ?? "http://127.0.0.1:9997").TrimEnd('/');
    private readonly string? _webRtcUrl =
        configuration["Camera:MediaMtxWebRtcUrl"]?.Trim().TrimEnd('/');

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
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

    private sealed record MediaMtxInfo(string? Version);

    public async Task SetPathAsync(
        Guid roomId,
        string rtspUrl,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        var path = Uri.EscapeDataString(PathName(roomId));
        var pathUrl = $"{_apiUrl}/v3/config/paths/get/{path}";
        using var current = await SendAsync(HttpMethod.Get, pathUrl, null, cancellationToken);
        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(current, "读取");
        }
        var method = current.StatusCode == HttpStatusCode.NotFound ? HttpMethod.Post : HttpMethod.Patch;
        var operation = method == HttpMethod.Post ? "add" : "patch";
        var configUrl = $"{_apiUrl}/v3/config/paths/{operation}/{path}";
        var source = AddCredentials(rtspUrl, username, password);
        using var response = await SendAsync(
            method,
            configUrl,
            new { source, sourceOnDemand = true, rtspTransport = "tcp" },
            cancellationToken);
        EnsureSuccess(response, "更新");
    }

    public async Task RemovePathAsync(Guid roomId, CancellationToken cancellationToken)
    {
        var path = Uri.EscapeDataString(PathName(roomId));
        var url = $"{_apiUrl}/v3/config/paths/delete/{path}";
        using var response = await SendAsync(HttpMethod.Delete, url, null, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(response, "移除");
        }
    }

    public async Task SetRecordingAsync(
        Guid roomId,
        string rtspUrl,
        string username,
        string password,
        string recordPath,
        bool recording,
        CancellationToken cancellationToken)
    {
        var path = Uri.EscapeDataString(PathName(roomId));
        var pathUrl = $"{_apiUrl}/v3/config/paths/get/{path}";
        using var current = await SendAsync(HttpMethod.Get, pathUrl, null, cancellationToken);
        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(current, "读取");
        }
        var method = current.StatusCode == HttpStatusCode.NotFound ? HttpMethod.Post : HttpMethod.Patch;
        var operation = method == HttpMethod.Post ? "add" : "patch";
        var configUrl = $"{_apiUrl}/v3/config/paths/{operation}/{path}";
        var source = AddCredentials(rtspUrl, username, password);
        var normalizedPath = recordPath.Replace('\\', '/');
        using var response = await SendAsync(
            method,
            configUrl,
            new
            {
                source,
                sourceOnDemand = true,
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

    public async Task StopRecordingAsync(Guid roomId, CancellationToken cancellationToken)
    {
        var path = Uri.EscapeDataString(PathName(roomId));
        using var response = await SendAsync(
            HttpMethod.Patch,
            $"{_apiUrl}/v3/config/paths/patch/{path}",
            new { record = false },
            cancellationToken);
        EnsureSuccess(response, "停止录像");
    }

    public string GetWebRtcUrl(Guid roomId, HttpRequest request)
    {
        var baseUrl = _webRtcUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            var scheme = request.IsHttps ? "https" : "http";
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

    public static string PathName(Guid roomId) => $"room-{roomId:N}";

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

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new CameraUnavailableException(
                $"MediaMTX {operation}摄像头流配置失败（HTTP {(int)response.StatusCode}）。");
        }
    }
}
