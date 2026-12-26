using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Integrations;

/// <summary>通过 ONVIF SOAP 发送摄像头连续移动与停止指令。</summary>
public sealed class OnvifPtzClient : IDisposable
{
    /// <summary>保存用于Soap的类型级状态。</summary>
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    /// <summary>保存用于Device的类型级状态。</summary>
    private static readonly XNamespace Device = "http://www.onvif.org/ver10/device/wsdl";
    /// <summary>保存用于Media的类型级状态。</summary>
    private static readonly XNamespace Media = "http://www.onvif.org/ver10/media/wsdl";
    /// <summary>保存用于Ptz的类型级状态。</summary>
    private static readonly XNamespace Ptz = "http://www.onvif.org/ver20/ptz/wsdl";
    /// <summary>保存用于Schema的类型级状态。</summary>
    private static readonly XNamespace Schema = "http://www.onvif.org/ver10/schema";
    /// <summary>保存用于Wsse的类型级状态。</summary>
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    /// <summary>保存用于Wsu的类型级状态。</summary>
    private static readonly XNamespace Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    /// <summary>保存用于Request Timeout的类型级状态。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    /// <summary>保存用于Service Profile Lifetime的类型级状态。</summary>
    private static readonly TimeSpan ServiceProfileLifetime = TimeSpan.FromMinutes(5);

    /// <summary>保存所属实例的http状态。</summary>
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, CachedServiceProfile> _serviceProfiles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _presetLocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>处理Onvif Ptz Client事件并执行相应副作用。</summary>
    public OnvifPtzClient()
        : this(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        })
    {
    }

    /// <summary>处理Onvif Ptz Client事件并执行相应副作用。</summary>
    internal OnvifPtzClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>发送或停止指定方向的连续移动。</summary>
    public async Task MoveAsync(
        string host,
        string username,
        string password,
        CameraPtzDirection direction,
        bool moving,
        CancellationToken cancellationToken)
    {
        // credentials：保存credentials值。
        var credentials = new CameraCredentials(username, password);
        // serviceProfile：保存service Profile值。
        var serviceProfile = await GetServiceProfileAsync(host, credentials, cancellationToken);
        if (serviceProfile is null)
        {
            throw new CameraUnavailableException("该摄像头未检测到 ONVIF PTZ 能力。");
        }

        // command：待执行的命令或数据库命令。
        XElement command;
        // action：保存action值。
        string action;
        if (!moving)
        {
            action = "http://www.onvif.org/ver20/ptz/wsdl/Stop";
            command = new XElement(
                Ptz + "Stop",
                new XElement(Ptz + "ProfileToken", serviceProfile.ProfileToken),
                new XElement(Ptz + "PanTilt", true),
                new XElement(Ptz + "Zoom", true));
        }
        else
        {
            var (pan, tilt, zoom) = Velocity(direction);
            action = "http://www.onvif.org/ver20/ptz/wsdl/ContinuousMove";
            command = new XElement(
                Ptz + "ContinuousMove",
                new XElement(Ptz + "ProfileToken", serviceProfile.ProfileToken),
                new XElement(Ptz + "Timeout", "PT5S"),
                new XElement(
                    Ptz + "Velocity",
                    new XElement(
                        Schema + "PanTilt",
                        new XAttribute("x", pan.ToString("0.0", CultureInfo.InvariantCulture)),
                        new XAttribute("y", tilt.ToString("0.0", CultureInfo.InvariantCulture))),
                    new XElement(
                        Schema + "Zoom",
                        new XAttribute("x", zoom.ToString("0.0", CultureInfo.InvariantCulture)))));
        }

        await SendSoapAsync(serviceProfile.PtzEndpoint, action, command, credentials, cancellationToken);
    }

    /// <summary>探测摄像头是否公开了带 PTZ 配置的 ONVIF 媒体配置文件。</summary>
    public async Task<bool> SupportsPtzAsync(
        string host,
        string username,
        string password,
        CancellationToken cancellationToken) =>
        await GetServiceProfileAsync(host, new CameraCredentials(username, password), cancellationToken) is not null;

    /// <summary>保存或调用指定编号的 ONVIF 预置位。</summary>
    public async Task PresetAsync(string host, string username, string password, int presetId, bool save,
        CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(presetId));
        // credentials：保存credentials值。
        var credentials = new CameraCredentials(username, password);
        // profile：保存profile值。
        var profile = await GetServiceProfileAsync(host, credentials, cancellationToken)
            ?? throw new CameraUnavailableException("该摄像头未检测到 ONVIF PTZ 能力。");
        // gate：保存gate值。
        var gate = _presetLocks.GetOrAdd($"{host}\n{profile.ProfileToken}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await ExecutePresetAsync(profile, credentials, presetId, save, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>执行执行Preset处理。</summary>
    private async Task ExecutePresetAsync(ServiceProfile profile, CameraCredentials credentials, int presetId, bool save,
        CancellationToken cancellationToken)
    {
        // presets：保存presets值。
        var presets = await SendSoapAsync(profile.PtzEndpoint,
            "http://www.onvif.org/ver20/ptz/wsdl/GetPresets",
            new XElement(Ptz + "GetPresets", new XElement(Ptz + "ProfileToken", profile.ProfileToken)),
            credentials, cancellationToken);
        // result：本次操作产生的结果。
        var result = presets.Descendants().FirstOrDefault(element => element.Name.LocalName == "GetPresetsResponse")
            ?? throw new CameraUnavailableException("摄像头 ONVIF 预置位列表响应无效。");
        // name：用于匹配或展示的名称。
        var name = $"RoomControl {presetId}";
        // entries：保存entries值。
        var entries = result.Elements().Where(element => element.Name.LocalName == "Preset").ToArray();
        // named：保存named值。
        var named = entries.Where(element =>
            element.Elements().Any(child => child.Name.LocalName == "Name" && child.Value == name)).ToArray();
        if (named.Length > 1)
            throw new CameraUnavailableException($"摄像头存在多个名称为 {name} 的预置位。");
        // preset：保存preset值。
        var preset = named.SingleOrDefault() ?? entries.FirstOrDefault(element =>
            element.Attribute("token")?.Value == presetId.ToString(CultureInfo.InvariantCulture));
        // token：认证、取消或控制所用的令牌。
        var token = preset?.Attribute("token")?.Value;
        if (preset is not null && string.IsNullOrWhiteSpace(token))
            throw new CameraUnavailableException("摄像头 ONVIF 预置位缺少标识。");

        if (!save)
        {
            if (token is null) throw new ArgumentException($"预置位 {presetId} 尚未保存。");
            await SendSoapAsync(profile.PtzEndpoint, "http://www.onvif.org/ver20/ptz/wsdl/GotoPreset",
                new XElement(Ptz + "GotoPreset", new XElement(Ptz + "ProfileToken", profile.ProfileToken),
                    new XElement(Ptz + "PresetToken", token)), credentials, cancellationToken);
            return;
        }

        // command：新创建的 待执行的命令或数据库命令。
        var command = new XElement(Ptz + "SetPreset", new XElement(Ptz + "ProfileToken", profile.ProfileToken),
            new XElement(Ptz + "PresetName", name));
        if (token is not null) command.Add(new XElement(Ptz + "PresetToken", token));
        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await SendSoapAsync(profile.PtzEndpoint, "http://www.onvif.org/ver20/ptz/wsdl/SetPreset",
            command, credentials, cancellationToken);
        // responseToken：保存令牌。
        var responseToken = response.Descendants().FirstOrDefault(element => element.Name.LocalName == "SetPresetResponse")?
            .Elements().FirstOrDefault(element => element.Name.LocalName == "PresetToken")?.Value;
        if (string.IsNullOrWhiteSpace(responseToken))
            throw new CameraUnavailableException("摄像头 ONVIF 保存预置位的响应缺少标识。");
    }

    /// <summary>释放Dispose。</summary>
    public void Dispose() => _http.Dispose();

    /// <summary>获取Service Profile。</summary>
    private async Task<ServiceProfile?> GetServiceProfileAsync(
        string host,
        CameraCredentials credentials,
        CancellationToken cancellationToken)
    {
        // cacheKey：保存键值。
        var cacheKey = CacheKey(host, credentials);
        if (_serviceProfiles.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.Profile;
        }

        // deviceEndpoint：保存device Endpoint值。
        var deviceEndpoint = new UriBuilder(Uri.UriSchemeHttp, host, 80, "/onvif/device_service").Uri;
        // capabilities：保存capabilities值。
        var capabilities = await SendSoapAsync(
            deviceEndpoint,
            "http://www.onvif.org/ver10/device/wsdl/GetCapabilities",
            new XElement(Device + "GetCapabilities", new XElement(Device + "Category", "All")),
            credentials,
            cancellationToken);
        // ptzEndpoint：保存ptz Endpoint值。
        var ptzEndpoint = FindServiceEndpoint(capabilities, "PTZ", host);
        // mediaEndpoint：保存media Endpoint值。
        var mediaEndpoint = FindServiceEndpoint(capabilities, "Media", host);
        if (ptzEndpoint is null || mediaEndpoint is null)
        {
            return CacheServiceProfile(cacheKey, null);
        }

        // profiles：保存profiles值。
        var profiles = await SendSoapAsync(
            mediaEndpoint,
            "http://www.onvif.org/ver10/media/wsdl/GetProfiles",
            new XElement(Media + "GetProfiles"),
            credentials,
            cancellationToken);
        // profile：保存profile值。
        var profile = profiles.Descendants()
            .FirstOrDefault(element =>
                element.Name.LocalName == "Profiles" &&
                element.Elements().Any(child => child.Name.LocalName == "PTZConfiguration"));
        // profileToken：保存令牌。
        var profileToken = profile?.Attribute("token")?.Value;
        if (string.IsNullOrWhiteSpace(profileToken))
        {
            return CacheServiceProfile(cacheKey, null);
        }

        return CacheServiceProfile(cacheKey, new ServiceProfile(ptzEndpoint, profileToken));
    }

    /// <summary>执行Cache Service Profile的具体处理。</summary>
    private ServiceProfile? CacheServiceProfile(string cacheKey, ServiceProfile? profile)
    {
        _serviceProfiles[cacheKey] = new CachedServiceProfile(
            profile,
            DateTimeOffset.UtcNow + ServiceProfileLifetime);
        // profile：保存profile值。
        return profile;
    }

    /// <summary>执行Cache Key的具体处理。</summary>
    private static string CacheKey(string host, CameraCredentials credentials)
    {
        // passwordHash：保存password Hash值。
        var passwordHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.Password)));
        return $"{host}\n{credentials.Username}\n{passwordHash}";
    }

    /// <summary>发送Soap并处理远端响应。</summary>
    private async Task<XDocument> SendSoapAsync(
        Uri endpoint,
        string action,
        XElement payload,
        CameraCredentials credentials,
        CancellationToken cancellationToken)
    {
        // timeout：等待操作结果的超时期限。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await SendRequestAsync(endpoint, action, payload, credentials, null, timeout.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && credentials.Username.Length > 0)
            {
                // challenge：保存challenge值。
                var challenge = response.Headers.WwwAuthenticate
                    .Select(header => header.ToString())
                    .FirstOrDefault(value => value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
                    ?? response.Headers.WwwAuthenticate
                        .Select(header => header.ToString())
                        .FirstOrDefault(value => value.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));
                // authorization：保存authorization值。
                var authorization = DigestAuth.CreateAuthorizationHeader(
                    challenge,
                    credentials.Username,
                    credentials.Password,
                    HttpMethod.Post.Method,
                    endpoint.PathAndQuery);
                if (authorization is not null)
                {
                    // authenticatedResponse：保存响应结果。
                    using var authenticatedResponse = await SendRequestAsync(
                        endpoint,
                        action,
                        payload,
                        credentials,
                        authorization,
                        timeout.Token);
                    return await ReadSoapResponseAsync(authenticatedResponse, timeout.Token);
                }
            }

            return await ReadSoapResponseAsync(response, timeout.Token);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("摄像头 ONVIF PTZ 请求超时。", error);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException($"无法连接摄像头 ONVIF 服务：{error.Message}", error);
        }
        // error：当前捕获并用于诊断的异常对象。
        catch (XmlException error)
        {
            throw new CameraUnavailableException("摄像头 ONVIF 服务返回了无效响应。", error);
        }
    }

    /// <summary>发送Request并处理远端响应。</summary>
    private async Task<HttpResponseMessage> SendRequestAsync(
        Uri endpoint,
        string action,
        XElement payload,
        CameraCredentials credentials,
        string? authorization,
        CancellationToken cancellationToken)
    {
        // envelope：保存envelope值。
        var envelope = BuildEnvelope(payload, credentials);
        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/soap+xml")
        };
        request.Content.Headers.ContentType!.Parameters.Add(
            new NameValueHeaderValue("action", $"\"{action}\""));
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>读取Soap Response并返回结果。</summary>
    private static async Task<XDocument> ReadSoapResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new CameraUnavailableException("摄像头 ONVIF 认证失败，请检查用户名和密码。");
        }

        // stream：异步操作返回的 流式读取或写入的资源。
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        // reader：保存reader值。
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 1024 * 1024
        });
        // document：异步操作返回的 已解析的结构化文档。
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        // fault：保存fault值。
        var fault = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Fault");
        if (fault is not null)
        {
            // reason：保存reason值。
            var reason = fault.Descendants().FirstOrDefault(element => element.Name.LocalName == "Text")?.Value;
            throw new CameraUnavailableException(
                string.IsNullOrWhiteSpace(reason) ? "摄像头拒绝了 ONVIF PTZ 请求。" : $"摄像头拒绝了 ONVIF PTZ 请求：{reason}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new CameraUnavailableException($"摄像头 ONVIF 服务返回 HTTP {(int)response.StatusCode}。");
        }

        // document：已解析的结构化文档。
        return document;
    }

    /// <summary>查找Service Endpoint。</summary>
    private static Uri? FindServiceEndpoint(XDocument capabilities, string serviceName, string expectedHost)
    {
        // service：本次调用的业务服务。
        var service = capabilities.Descendants().FirstOrDefault(element => element.Name.LocalName == serviceName);
        // address：保存address值。
        var address = service?.DescendantsAndSelf()
            .FirstOrDefault(element => element.Name.LocalName == "XAddr")?.Value;
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") ||
            !string.Equals(endpoint.IdnHost, expectedHost, StringComparison.OrdinalIgnoreCase) ||
            endpoint.UserInfo.Length > 0 ||
            endpoint.Fragment.Length > 0)
        {
            throw new CameraUnavailableException(
                $"摄像头返回的 ONVIF {serviceName} 服务地址无效，或主机与 RTSP 地址不一致。");
        }

        // endpoint：保存endpoint值。
        return endpoint;
    }

    /// <summary>执行static的具体处理。</summary>
    private static (float Pan, float Tilt, float Zoom) Velocity(CameraPtzDirection direction) =>
        direction switch
        {
            CameraPtzDirection.Up => (0, 0.5f, 0),
            CameraPtzDirection.Down => (0, -0.5f, 0),
            CameraPtzDirection.Left => (-0.5f, 0, 0),
            CameraPtzDirection.Right => (0.5f, 0, 0),
            CameraPtzDirection.ZoomIn => (0, 0, 0.5f),
            CameraPtzDirection.ZoomOut => (0, 0, -0.5f),
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };

    /// <summary>执行构造Envelope处理。</summary>
    private static string BuildEnvelope(XElement payload, CameraCredentials credentials)
    {
        // header：保存header值。
        var header = new XElement(Soap + "Header");
        if (credentials.Username.Length > 0)
        {
            // nonce：保存nonce值。
            var nonce = RandomNumberGenerator.GetBytes(16);
            // created：保存created值。
            var created = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            // digestInput：保存digest Input值。
            var digestInput = new byte[nonce.Length + Encoding.UTF8.GetByteCount(created) +
                Encoding.UTF8.GetByteCount(credentials.Password)];
            nonce.CopyTo(digestInput, 0);
            // createdBytes：保存created Bytes值。
            var createdBytes = Encoding.UTF8.GetBytes(created);
            createdBytes.CopyTo(digestInput, nonce.Length);
            Encoding.UTF8.GetBytes(credentials.Password).CopyTo(digestInput, nonce.Length + createdBytes.Length);
            // passwordDigest：保存password Digest值。
            var passwordDigest = Convert.ToBase64String(SHA1.HashData(digestInput));

            header.Add(new XElement(
                Wsse + "Security",
                new XAttribute(Soap + "mustUnderstand", "true"),
                new XElement(
                    Wsse + "UsernameToken",
                    new XElement(Wsse + "Username", credentials.Username),
                    new XElement(
                        Wsse + "Password",
                        new XAttribute(
                            "Type",
                            "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest"),
                        passwordDigest),
                    new XElement(
                        Wsse + "Nonce",
                        new XAttribute(
                            "EncodingType",
                            "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary"),
                        Convert.ToBase64String(nonce)),
                    new XElement(Wsu + "Created", created))));
        }

        // document：新创建的 已解析的结构化文档。
        var document = new XDocument(
            new XElement(
                Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", Soap),
                new XElement(Soap + "Header", header.Elements()),
                new XElement(Soap + "Body", payload)));
        return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>表示Camera Credentials相关的数据和职责。</summary>
    /// <summary>执行Camera Credentials的具体处理。</summary>
    private sealed record CameraCredentials(string Username, string Password);
    /// <summary>表示Service Profile相关的数据和职责。</summary>
    /// <summary>执行Service Profile的具体处理。</summary>
    private sealed record ServiceProfile(Uri PtzEndpoint, string ProfileToken);
    /// <summary>表示Cached Service Profile相关的数据和职责。</summary>
    /// <summary>执行Cached Service Profile的具体处理。</summary>
    private sealed record CachedServiceProfile(ServiceProfile? Profile, DateTimeOffset ExpiresAtUtc);
}
