using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Integrations;

/// <summary>摄像头 PTZ 协议门面：优先使用 ONVIF，不支持或不可用时回退海康 ISAPI，并缓存探测结果。</summary>
public sealed class CameraPtzClient(OnvifPtzClient onvif, IsapiPtzClient isapi, ILogger<CameraPtzClient> logger)
{
    /// <summary>PTZ 协议探测结果的缓存时长；命中缓存时滑动续期。</summary>
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, CachedProtocol> _protocols = new(StringComparer.Ordinal);

    /// <summary>判断摄像头是否具备可用的 PTZ 控制能力。</summary>
    /// <returns>ONVIF 或海康 ISAPI 任一可用时为 <c>true</c>；探测期间 ONVIF 不可用且 ISAPI 也不支持时抛出 <see cref="CameraUnavailableException"/>。</returns>
    public async Task<bool> SupportsPtzAsync(string host, string rtspUrl, int legacyChannel, string username,
        string password, CancellationToken cancellationToken) =>
        await ResolveAsync(host, rtspUrl, legacyChannel, username, password, cancellationToken) != Protocol.None;

    /// <summary>开始或停止指定方向的云台连续移动。</summary>
    /// <param name="moving">为 <c>true</c> 时开始移动；为 <c>false</c> 时停止移动，摄像头不支持 PTZ 时静默忽略。</param>
    /// <exception cref="ArgumentException">需要开始移动但未检测到受支持的 PTZ 协议。</exception>
    public async Task MoveAsync(string host, string rtspUrl, int legacyChannel, string username, string password,
        CameraPtzDirection direction, bool moving, CancellationToken cancellationToken)
    {
        // RTSP 路径中的通道号优先于历史遗留的 legacyChannel 字段。
        var channel = Channel(rtspUrl, legacyChannel);
        var protocol = await ResolveAsync(host, rtspUrl, legacyChannel, username, password, cancellationToken);
        if (protocol == Protocol.Onvif)
            await onvif.MoveAsync(host, username, password, direction, moving, cancellationToken);
        else if (protocol == Protocol.Isapi)
            await isapi.MoveAsync(host, channel, username, password, direction, moving, cancellationToken);
        else if (moving)
            throw new ArgumentException("该摄像头未检测到支持的 PTZ 能力。");
    }

    /// <summary>保存当前位置到预置位，或调用已保存的预置位。</summary>
    /// <param name="save">为 <c>true</c> 时保存到预置位；为 <c>false</c> 时转到该预置位。</param>
    /// <exception cref="ArgumentException">预置位编号不在 1–6 范围内，或摄像头未检测到受支持的 PTZ 协议。</exception>
    public async Task PresetAsync(string host, string rtspUrl, int legacyChannel, string username, string password,
        string roomName, int presetId, bool save, CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentException("预置位编号必须为 1–6。");
        var protocol = await ResolveAsync(host, rtspUrl, legacyChannel, username, password, cancellationToken);
        if (protocol == Protocol.Onvif)
            await onvif.PresetAsync(host, username, password, roomName, presetId, save, cancellationToken);
        else if (protocol == Protocol.Isapi)
            await isapi.PresetAsync(host, Channel(rtspUrl, legacyChannel), username, password, roomName, presetId, save, cancellationToken);
        else
            throw new ArgumentException("该摄像头未检测到支持的 PTZ 能力。");
    }

    /// <summary>解析并缓存摄像头使用的 PTZ 协议，按主机、通道、用户名与会话凭据区分缓存项。</summary>
    private async Task<Protocol> ResolveAsync(string host, string rtspUrl, int legacyChannel, string username,
        string password, CancellationToken cancellationToken)
    {
        var channel = Channel(rtspUrl, legacyChannel);
        // 仅用密码哈希参与缓存键，避免明文密码留在内存缓存中。
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        var key = $"{host.ToLowerInvariant()}\n{channel}\n{username}\n{hash}";
        if (_protocols.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            _protocols[key] = cached with { ExpiresAtUtc = DateTimeOffset.UtcNow + CacheLifetime };
            return cached.Protocol;
        }

        // 记录 ONVIF 不可用异常：若后续 ISAPI 也不支持，则以该异常提示摄像头不可达而非不支持。
        CameraUnavailableException? onvifError = null;
        try
        {
            if (await onvif.SupportsPtzAsync(host, username, password, cancellationToken))
                return Cache(key, Protocol.Onvif);
        }
        catch (CameraUnavailableException error)
        {
            onvifError = error;
            logger.LogDebug(error, "ONVIF PTZ 检测失败，尝试 ISAPI，摄像头 {Host}", host);
        }

        if (await isapi.SupportsPtzAsync(host, channel, username, password, cancellationToken))
            return Cache(key, Protocol.Isapi);
        if (onvifError is not null) throw onvifError;
        return Cache(key, Protocol.None);
    }

    /// <summary>写入协议探测结果并重置过期时间。</summary>
    private Protocol Cache(string key, Protocol protocol)
    {
        _protocols[key] = new CachedProtocol(protocol, DateTimeOffset.UtcNow + CacheLifetime);
        return protocol;
    }

    /// <summary>从海康 RTSP 路径 <c>/Streaming/Channels/{通道}{码流}</c> 推导通道号，无法识别时回退到旧配置通道（默认 1）。</summary>
    internal static int Channel(string rtspUrl, int legacyChannel)
    {
        if (Uri.TryCreate(rtspUrl, UriKind.Absolute, out var uri))
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // 例如 101 表示 1 通道主码流、102 表示 1 通道子码流；通道需在 1–99 之间。
            if (parts.Length == 3 && parts[0].Equals("Streaming", StringComparison.OrdinalIgnoreCase) &&
                parts[1].Equals("Channels", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var streamId) &&
                streamId / 100 is > 0 and <= 99 && streamId % 100 is 1 or 2)
                return streamId / 100;
        }
        return legacyChannel is > 0 and <= 99 ? legacyChannel : 1;
    }

    /// <summary>探测到的摄像头 PTZ 协议种类。</summary>
    private enum Protocol { None, Onvif, Isapi }
    /// <summary>带过期时间的协议探测缓存项。</summary>
    private sealed record CachedProtocol(Protocol Protocol, DateTimeOffset ExpiresAtUtc);
}
