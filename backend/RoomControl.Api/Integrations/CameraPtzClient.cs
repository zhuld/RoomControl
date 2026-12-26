using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Integrations;

/// <summary>优先使用 ONVIF，不能使用时尝试海康 ISAPI。</summary>
public sealed class CameraPtzClient(OnvifPtzClient onvif, IsapiPtzClient isapi, ILogger<CameraPtzClient> logger)
{
    /// <summary>保存用于Cache Lifetime的类型级状态。</summary>
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, CachedProtocol> _protocols = new(StringComparer.Ordinal);

    /// <summary>判断是否支持Ptz。</summary>
    public async Task<bool> SupportsPtzAsync(string host, string rtspUrl, int legacyChannel, string username,
        string password, CancellationToken cancellationToken) =>
        await ResolveAsync(host, rtspUrl, legacyChannel, username, password, cancellationToken) != Protocol.None;

    /// <summary>执行移动Move处理。</summary>
    public async Task MoveAsync(string host, string rtspUrl, int legacyChannel, string username, string password,
        CameraPtzDirection direction, bool moving, CancellationToken cancellationToken)
    {
        // channel：通信或媒体通道标识。
        var channel = Channel(rtspUrl, legacyChannel);
        // protocol：保存protocol值。
        var protocol = await ResolveAsync(host, rtspUrl, legacyChannel, username, password, cancellationToken);
        if (protocol == Protocol.Onvif)
            await onvif.MoveAsync(host, username, password, direction, moving, cancellationToken);
        else if (protocol == Protocol.Isapi)
            await isapi.MoveAsync(host, channel, username, password, direction, moving, cancellationToken);
        else if (moving)
            throw new ArgumentException("该摄像头未检测到支持的 PTZ 能力。");
    }

    /// <summary>执行Preset的具体处理。</summary>
    public async Task PresetAsync(string host, string rtspUrl, int legacyChannel, string username, string password,
        int presetId, bool save, CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentException("预置位编号必须为 1–6。");
        // protocol：保存protocol值。
        var protocol = await ResolveAsync(host, rtspUrl, legacyChannel, username, password, cancellationToken);
        if (protocol == Protocol.Onvif)
            await onvif.PresetAsync(host, username, password, presetId, save, cancellationToken);
        else if (protocol == Protocol.Isapi)
            await isapi.PresetAsync(host, Channel(rtspUrl, legacyChannel), username, password, presetId, save, cancellationToken);
        else
            throw new ArgumentException("该摄像头未检测到支持的 PTZ 能力。");
    }

    /// <summary>执行解析或确定Resolve处理。</summary>
    private async Task<Protocol> ResolveAsync(string host, string rtspUrl, int legacyChannel, string username,
        string password, CancellationToken cancellationToken)
    {
        // channel：通信或媒体通道标识。
        var channel = Channel(rtspUrl, legacyChannel);
        // hash：经哈希算法计算的摘要。
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        // key：用于查找、加密或签名的键。
        var key = $"{host.ToLowerInvariant()}\n{channel}\n{username}\n{hash}";
        if (_protocols.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            _protocols[key] = cached with { ExpiresAtUtc = DateTimeOffset.UtcNow + CacheLifetime };
            return cached.Protocol;
        }

        // onvifError：保存错误信息。
        CameraUnavailableException? onvifError = null;
        try
        {
            if (await onvif.SupportsPtzAsync(host, username, password, cancellationToken))
                return Cache(key, Protocol.Onvif);
        }
        // error：当前捕获并用于诊断的异常对象。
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

    /// <summary>执行Cache的具体处理。</summary>
    private Protocol Cache(string key, Protocol protocol)
    {
        _protocols[key] = new CachedProtocol(protocol, DateTimeOffset.UtcNow + CacheLifetime);
        // protocol：保存protocol值。
        return protocol;
    }

    /// <summary>执行Channel的具体处理。</summary>
    internal static int Channel(string rtspUrl, int legacyChannel)
    {
        if (Uri.TryCreate(rtspUrl, UriKind.Absolute, out var uri))
        {
            // parts：保存parts值。
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && parts[0].Equals("Streaming", StringComparison.OrdinalIgnoreCase) &&
                parts[1].Equals("Channels", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var streamId) &&
                streamId / 100 is > 0 and <= 99 && streamId % 100 is 1 or 2)
                return streamId / 100;
        }
        return legacyChannel is > 0 and <= 99 ? legacyChannel : 1;
    }

    /// <summary>表示Protocol相关的数据和职责。</summary>
    private enum Protocol { None, Onvif, Isapi }
    /// <summary>表示Cached Protocol相关的数据和职责。</summary>
    /// <summary>执行Cached Protocol的具体处理。</summary>
    private sealed record CachedProtocol(Protocol Protocol, DateTimeOffset ExpiresAtUtc);
}
