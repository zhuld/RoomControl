using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Integrations;

/// <summary>通过 ONVIF SOAP 检测云台能力，并发送连续移动、停止与预置位控制指令。</summary>
public sealed class OnvifPtzClient : IDisposable
{
    /// <summary>SOAP 1.2 信封命名空间。</summary>
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    /// <summary>ONVIF Device 服务命名空间。</summary>
    private static readonly XNamespace Device = "http://www.onvif.org/ver10/device/wsdl";
    /// <summary>ONVIF Media 服务命名空间。</summary>
    private static readonly XNamespace Media = "http://www.onvif.org/ver10/media/wsdl";
    /// <summary>ONVIF PTZ 服务命名空间。</summary>
    private static readonly XNamespace Ptz = "http://www.onvif.org/ver20/ptz/wsdl";
    /// <summary>ONVIF 公共类型（Schema）命名空间。</summary>
    private static readonly XNamespace Schema = "http://www.onvif.org/ver10/schema";
    /// <summary>WS-Security 用户名令牌命名空间。</summary>
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    /// <summary>WS-Security 时间戳/工具命名空间。</summary>
    private static readonly XNamespace Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    /// <summary>单次 ONVIF SOAP 请求（含认证重试）的总超时时间。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    /// <summary>ONVIF 服务地址与 PTZ 配置文件探测结果（含“不支持”负缓存）的有效期。</summary>
    private static readonly TimeSpan ServiceProfileLifetime = TimeSpan.FromMinutes(5);

    /// <summary>禁用自动跳转、带 5 秒连接超时的 HTTP 客户端。</summary>
    private readonly HttpClient _http;
    /// <summary>按主机与凭据缓存 ONVIF 服务地址和 PTZ 配置文件；<c>Profile</c> 为 <c>null</c> 表示该摄像头不支持 PTZ。</summary>
    private readonly ConcurrentDictionary<string, CachedServiceProfile> _serviceProfiles =
        new(StringComparer.OrdinalIgnoreCase);
    /// <summary>按主机与配置文件令牌串行化预置位读写，避免并发保存产生重名预置位。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _presetLocks = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>是否通过显式兼容配置允许明文 HTTP PTZ 控制。</summary>
    private readonly bool _allowInsecureHttp;

    /// <summary>创建默认实例：使用不自动跳转、连接超时 5 秒的 HTTP 处理器，请求超时由每次调用单独控制。</summary>
    public OnvifPtzClient(IConfiguration configuration)
        : this(
            CameraNetworkPolicy.CreateHttpHandler(TimeSpan.FromSeconds(5)),
            CameraNetworkPolicy.AllowsInsecurePtzHttp(configuration))
    {
    }

    /// <summary>使用指定 HTTP 处理器创建实例，供测试替换网络层。</summary>
    internal OnvifPtzClient(HttpMessageHandler handler, bool allowInsecureHttp = true)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _allowInsecureHttp = allowInsecureHttp;
    }

    /// <summary>发送摄像头连续移动指令，或停止当前移动。</summary>
    /// <param name="direction">移动方向；停止时忽略该参数。</param>
    /// <param name="moving">为 <c>true</c> 时发送 <c>ContinuousMove</c>（5 秒超时）；为 <c>false</c> 时同时停止云台与变焦。</param>
    /// <exception cref="CameraUnavailableException">摄像头不支持 ONVIF PTZ、认证失败或请求失败。</exception>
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
            // 停止指令同时作用于 PanTilt 与 Zoom，避免残留变焦运动。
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
            // ONVIF 速度分量为 -1.0~1.0，这里固定使用 ±0.5；Timeout 让设备在停止指令丢失时自动停转。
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
    /// <remarks>探测结果（包括不支持）会缓存 5 分钟；网络或认证故障不会被缓存，并抛出 <see cref="CameraUnavailableException"/>。</remarks>
    public async Task<bool> SupportsPtzAsync(
        string host,
        string username,
        string password,
        CancellationToken cancellationToken) =>
        await GetServiceProfileAsync(host, new CameraCredentials(username, password), cancellationToken) is not null;

    /// <summary>保存或调用指定编号的 ONVIF 预置位。</summary>
    /// <param name="presetId">预置位编号，仅支持 1–6。</param>
    /// <param name="save">为 <c>true</c> 时保存当前位置；为 <c>false</c> 时转到已保存的预置位。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="presetId"/> 不在 1–6 之间。</exception>
    /// <exception cref="ArgumentException">调用尚未保存的预置位。</exception>
    /// <exception cref="CameraUnavailableException">摄像头不支持 ONVIF PTZ 或请求失败。</exception>
    public async Task PresetAsync(string host, string username, string password, string roomName,
        int presetId, bool save, CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(presetId));
        var credentials = new CameraCredentials(username, password);
        var profile = await GetServiceProfileAsync(host, credentials, cancellationToken)
            ?? throw new CameraUnavailableException("该摄像头未检测到 ONVIF PTZ 能力。");
        // 同一摄像头的 GetPresets+SetPreset 查询与写入需串行，避免并发创建同名预置位。
        var gate = _presetLocks.GetOrAdd($"{host}\n{profile.ProfileToken}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await ExecutePresetAsync(profile, credentials, roomName, presetId, save, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>读取设备预置位列表，按教室名称和预置位编号定位预置位，并执行保存或调用。</summary>
    private async Task ExecutePresetAsync(ServiceProfile profile, CameraCredentials credentials, string roomName,
        int presetId, bool save, CancellationToken cancellationToken)
    {
        var presets = await SendSoapAsync(profile.PtzEndpoint,
            "http://www.onvif.org/ver20/ptz/wsdl/GetPresets",
            new XElement(Ptz + "GetPresets", new XElement(Ptz + "ProfileToken", profile.ProfileToken)),
            credentials, cancellationToken);
        var result = presets.Descendants().FirstOrDefault(element => element.Name.LocalName == "GetPresetsResponse")
            ?? throw new CameraUnavailableException("摄像头 ONVIF 预置位列表响应无效。");
        // 统一用业务命名的预置位名称识别本系统保存的槽位，避免不同摄像头 token 分配差异。
        var name = PresetName(roomName, presetId);
        var entries = result.Elements().Where(element => element.Name.LocalName == "Preset").ToArray();
        var named = entries.Where(element =>
            element.Elements().Any(child => child.Name.LocalName == "Name" && child.Value == name)).ToArray();
        if (named.Length > 1)
            throw new CameraUnavailableException($"摄像头存在多个名称为 {name} 的预置位。");
        var preset = named.SingleOrDefault();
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

        // 已有槽位时携带原 token 覆盖，否则由设备分配新 token。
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

    /// <summary>按教室名称和预置位编号生成设备端预置位名称。</summary>
    internal static string PresetName(string roomName, int presetId) =>
        $"{roomName.Trim()} {presetId}";

    /// <summary>释放底层 HTTP 客户端。</summary>
    public void Dispose() => _http.Dispose();

    /// <summary>获取（或探测并缓存）指定凭据下可用的 ONVIF PTZ 服务地址与 PTZ 配置文件。</summary>
    /// <returns>没有 PTZ 服务或没有带 PTZ 配置的媒体配置文件时返回 <c>null</c>。</returns>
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

        var deviceEndpoint = new UriBuilder(
            _allowInsecureHttp ? Uri.UriSchemeHttp : Uri.UriSchemeHttps,
            host,
            _allowInsecureHttp ? 80 : 443,
            "/onvif/device_service").Uri;
        CameraNetworkPolicy.ValidatePtzEndpoint(deviceEndpoint, _allowInsecureHttp);
        // 先取设备能力中的 PTZ 与 Media 服务地址，再取媒体配置文件确认 PTZ 能力。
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
        // 只有包含 PTZConfiguration 子节点的配置文件才能用于云台控制。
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

    /// <summary>写入服务配置文件探测结果（允许为 <c>null</c> 的负缓存）并刷新过期时间。</summary>
    private ServiceProfile? CacheServiceProfile(string cacheKey, ServiceProfile? profile)
    {
        _serviceProfiles[cacheKey] = new CachedServiceProfile(
            profile,
            DateTimeOffset.UtcNow + ServiceProfileLifetime);
        return profile;
    }

    /// <summary>以主机、用户名与密码 SHA-256 组成缓存键，避免在缓存键中保存明文密码。</summary>
    private static string CacheKey(string host, CameraCredentials credentials)
    {
        var passwordHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.Password)));
        return $"{host}\n{credentials.Username}\n{passwordHash}";
    }

    /// <summary>发送 SOAP 请求；收到 401 且配置了用户名时按 Digest 优先/Basic 回退重试一次，并统一映射超时、连接与 XML 解析错误。</summary>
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
                // 设备可能同时返回多种挑战，优先选择 Digest，其次 Basic。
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
            // 仅调用方未主动取消时视为超时。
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

    /// <summary>构造 SOAP 信封与 WS-Security 头并发送 POST 请求；每次尝试都会生成新的随机 Nonce 与时间戳。</summary>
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
        // SOAP 1.2 通过 Content-Type 的 action 参数声明操作。
        request.Content.Headers.ContentType!.Parameters.Add(
            new NameValueHeaderValue("action", $"\"{action}\""));
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>解析 SOAP 响应：401 映射为认证失败，禁用 DTD/外部实体并限制 1 MiB，SOAP Fault 与 HTTP 失败均转换为 <see cref="CameraUnavailableException"/>。</summary>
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
        // ONVIF 业务拒绝通常以 HTTP 400/500 携带 SOAP Fault 返回，优先提取可读的 Text 原因。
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

    /// <summary>从 GetCapabilities 响应中查找指定服务的 XAddr，并校验其为 HTTP(S) 且主机与 RTSP 主机一致，防止被引导到其它地址。</summary>
    private Uri? FindServiceEndpoint(XDocument capabilities, string serviceName, string expectedHost)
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

        CameraNetworkPolicy.ValidatePtzEndpoint(endpoint, _allowInsecureHttp);
        return endpoint;
    }

    /// <summary>把移动方向映射为 ONVIF 速度向量（云台 ±0.5、变焦 ±0.5）。</summary>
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

    /// <summary>构造 SOAP 1.2 信封；配置了用户名时在 Header 中加入 WS-Security UsernameToken，密码使用 SHA1 PasswordDigest。</summary>
    private static string BuildEnvelope(XElement payload, CameraCredentials credentials)
    {
        var header = new XElement(Soap + "Header");
        if (credentials.Username.Length > 0)
        {
            var nonce = RandomNumberGenerator.GetBytes(16);
            var created = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            // WS-Security PasswordDigest = Base64(SHA1(nonce 原始字节 + Created UTF-8 + Password UTF-8))。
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

    /// <summary>ONVIF 请求使用的摄像头账号密码。</summary>
    private sealed record CameraCredentials(string Username, string Password);
    /// <summary>已探测到的 ONVIF PTZ 服务地址与媒体配置文件令牌。</summary>
    private sealed record ServiceProfile(Uri PtzEndpoint, string ProfileToken);
    /// <summary>带过期时间的服务配置文件缓存项；<c>Profile</c> 为 <c>null</c> 表示摄像头不支持 PTZ。</summary>
    private sealed record CachedServiceProfile(ServiceProfile? Profile, DateTimeOffset ExpiresAtUtc);
}
