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
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Device = "http://www.onvif.org/ver10/device/wsdl";
    private static readonly XNamespace Media = "http://www.onvif.org/ver10/media/wsdl";
    private static readonly XNamespace Ptz = "http://www.onvif.org/ver20/ptz/wsdl";
    private static readonly XNamespace Schema = "http://www.onvif.org/ver10/schema";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ServiceProfileLifetime = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, CachedServiceProfile> _serviceProfiles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _presetLocks = new(StringComparer.OrdinalIgnoreCase);

    public OnvifPtzClient()
        : this(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        })
    {
    }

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
        var credentials = new CameraCredentials(username, password);
        var serviceProfile = await GetServiceProfileAsync(host, credentials, cancellationToken);
        if (serviceProfile is null)
        {
            throw new CameraUnavailableException("该摄像头未检测到 ONVIF PTZ 能力。");
        }

        XElement command;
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
        if (presetId is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(presetId));
        var credentials = new CameraCredentials(username, password);
        var profile = await GetServiceProfileAsync(host, credentials, cancellationToken)
            ?? throw new CameraUnavailableException("该摄像头未检测到 ONVIF PTZ 能力。");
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

    private async Task ExecutePresetAsync(ServiceProfile profile, CameraCredentials credentials, int presetId, bool save,
        CancellationToken cancellationToken)
    {
        var presets = await SendSoapAsync(profile.PtzEndpoint,
            "http://www.onvif.org/ver20/ptz/wsdl/GetPresets",
            new XElement(Ptz + "GetPresets", new XElement(Ptz + "ProfileToken", profile.ProfileToken)),
            credentials, cancellationToken);
        var result = presets.Descendants().FirstOrDefault(element => element.Name.LocalName == "GetPresetsResponse")
            ?? throw new CameraUnavailableException("摄像头 ONVIF 预置位列表响应无效。");
        var name = $"RoomControl {presetId}";
        var entries = result.Elements().Where(element => element.Name.LocalName == "Preset").ToArray();
        var named = entries.Where(element =>
            element.Elements().Any(child => child.Name.LocalName == "Name" && child.Value == name)).ToArray();
        if (named.Length > 1)
            throw new CameraUnavailableException($"摄像头存在多个名称为 {name} 的预置位。");
        var preset = named.SingleOrDefault() ?? entries.FirstOrDefault(element =>
            element.Attribute("token")?.Value == presetId.ToString(CultureInfo.InvariantCulture));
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

        var command = new XElement(Ptz + "SetPreset", new XElement(Ptz + "ProfileToken", profile.ProfileToken),
            new XElement(Ptz + "PresetName", name));
        if (token is not null) command.Add(new XElement(Ptz + "PresetToken", token));
        var response = await SendSoapAsync(profile.PtzEndpoint, "http://www.onvif.org/ver20/ptz/wsdl/SetPreset",
            command, credentials, cancellationToken);
        var responseToken = response.Descendants().FirstOrDefault(element => element.Name.LocalName == "SetPresetResponse")?
            .Elements().FirstOrDefault(element => element.Name.LocalName == "PresetToken")?.Value;
        if (string.IsNullOrWhiteSpace(responseToken))
            throw new CameraUnavailableException("摄像头 ONVIF 保存预置位的响应缺少标识。");
    }

    public void Dispose() => _http.Dispose();

    private async Task<ServiceProfile?> GetServiceProfileAsync(
        string host,
        CameraCredentials credentials,
        CancellationToken cancellationToken)
    {
        var cacheKey = CacheKey(host, credentials);
        if (_serviceProfiles.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.Profile;
        }

        var deviceEndpoint = new UriBuilder(Uri.UriSchemeHttp, host, 80, "/onvif/device_service").Uri;
        var capabilities = await SendSoapAsync(
            deviceEndpoint,
            "http://www.onvif.org/ver10/device/wsdl/GetCapabilities",
            new XElement(Device + "GetCapabilities", new XElement(Device + "Category", "All")),
            credentials,
            cancellationToken);
        var ptzEndpoint = FindServiceEndpoint(capabilities, "PTZ", host);
        var mediaEndpoint = FindServiceEndpoint(capabilities, "Media", host);
        if (ptzEndpoint is null || mediaEndpoint is null)
        {
            return CacheServiceProfile(cacheKey, null);
        }

        var profiles = await SendSoapAsync(
            mediaEndpoint,
            "http://www.onvif.org/ver10/media/wsdl/GetProfiles",
            new XElement(Media + "GetProfiles"),
            credentials,
            cancellationToken);
        var profile = profiles.Descendants()
            .FirstOrDefault(element =>
                element.Name.LocalName == "Profiles" &&
                element.Elements().Any(child => child.Name.LocalName == "PTZConfiguration"));
        var profileToken = profile?.Attribute("token")?.Value;
        if (string.IsNullOrWhiteSpace(profileToken))
        {
            return CacheServiceProfile(cacheKey, null);
        }

        return CacheServiceProfile(cacheKey, new ServiceProfile(ptzEndpoint, profileToken));
    }

    private ServiceProfile? CacheServiceProfile(string cacheKey, ServiceProfile? profile)
    {
        _serviceProfiles[cacheKey] = new CachedServiceProfile(
            profile,
            DateTimeOffset.UtcNow + ServiceProfileLifetime);
        return profile;
    }

    private static string CacheKey(string host, CameraCredentials credentials)
    {
        var passwordHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.Password)));
        return $"{host}\n{credentials.Username}\n{passwordHash}";
    }

    private async Task<XDocument> SendSoapAsync(
        Uri endpoint,
        string action,
        XElement payload,
        CameraCredentials credentials,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await SendRequestAsync(endpoint, action, payload, credentials, null, timeout.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && credentials.Username.Length > 0)
            {
                var challenge = response.Headers.WwwAuthenticate
                    .Select(header => header.ToString())
                    .FirstOrDefault(value => value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
                    ?? response.Headers.WwwAuthenticate
                        .Select(header => header.ToString())
                        .FirstOrDefault(value => value.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));
                var authorization = DigestAuth.CreateAuthorizationHeader(
                    challenge,
                    credentials.Username,
                    credentials.Password,
                    HttpMethod.Post.Method,
                    endpoint.PathAndQuery);
                if (authorization is not null)
                {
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
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnavailableException("摄像头 ONVIF PTZ 请求超时。", error);
        }
        catch (HttpRequestException error)
        {
            throw new CameraUnavailableException($"无法连接摄像头 ONVIF 服务：{error.Message}", error);
        }
        catch (XmlException error)
        {
            throw new CameraUnavailableException("摄像头 ONVIF 服务返回了无效响应。", error);
        }
    }

    private async Task<HttpResponseMessage> SendRequestAsync(
        Uri endpoint,
        string action,
        XElement payload,
        CameraCredentials credentials,
        string? authorization,
        CancellationToken cancellationToken)
    {
        var envelope = BuildEnvelope(payload, credentials);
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

    private static async Task<XDocument> ReadSoapResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new CameraUnavailableException("摄像头 ONVIF 认证失败，请检查用户名和密码。");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 1024 * 1024
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        var fault = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Fault");
        if (fault is not null)
        {
            var reason = fault.Descendants().FirstOrDefault(element => element.Name.LocalName == "Text")?.Value;
            throw new CameraUnavailableException(
                string.IsNullOrWhiteSpace(reason) ? "摄像头拒绝了 ONVIF PTZ 请求。" : $"摄像头拒绝了 ONVIF PTZ 请求：{reason}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new CameraUnavailableException($"摄像头 ONVIF 服务返回 HTTP {(int)response.StatusCode}。");
        }

        return document;
    }

    private static Uri? FindServiceEndpoint(XDocument capabilities, string serviceName, string expectedHost)
    {
        var service = capabilities.Descendants().FirstOrDefault(element => element.Name.LocalName == serviceName);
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

        return endpoint;
    }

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

    private static string BuildEnvelope(XElement payload, CameraCredentials credentials)
    {
        var header = new XElement(Soap + "Header");
        if (credentials.Username.Length > 0)
        {
            var nonce = RandomNumberGenerator.GetBytes(16);
            var created = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var digestInput = new byte[nonce.Length + Encoding.UTF8.GetByteCount(created) +
                Encoding.UTF8.GetByteCount(credentials.Password)];
            nonce.CopyTo(digestInput, 0);
            var createdBytes = Encoding.UTF8.GetBytes(created);
            createdBytes.CopyTo(digestInput, nonce.Length);
            Encoding.UTF8.GetBytes(credentials.Password).CopyTo(digestInput, nonce.Length + createdBytes.Length);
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

        var document = new XDocument(
            new XElement(
                Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", Soap),
                new XElement(Soap + "Header", header.Elements()),
                new XElement(Soap + "Body", payload)));
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private sealed record CameraCredentials(string Username, string Password);
    private sealed record ServiceProfile(Uri PtzEndpoint, string ProfileToken);
    private sealed record CachedServiceProfile(ServiceProfile? Profile, DateTimeOffset ExpiresAtUtc);
}
