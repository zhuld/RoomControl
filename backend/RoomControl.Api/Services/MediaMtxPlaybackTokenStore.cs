using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace RoomControl.Api.Services;

/// <summary>Stores expiring playback grants scoped to a room and authenticated account.</summary>
public sealed class MediaMtxPlaybackTokenStore(TimeProvider timeProvider)
{
    /// <summary>保存用于Token Lifetime的类型级状态。</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(8);
    private readonly ConcurrentDictionary<string, PlaybackGrant> _grants = new(StringComparer.Ordinal);

    /// <summary>判断是否满足Issue条件。</summary>
    public string Issue(Guid roomId, Guid userId, string securityStamp)
    {
        // now：保存now值。
        var now = timeProvider.GetUtcNow();
        foreach (var (token, grant) in _grants)
        {
            if (grant.ExpiresAtUtc <= now)
            {
                _grants.TryRemove(token, out _);
            }
        }

        // value：经判断或转换后的单个值。
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        _grants[value] = new PlaybackGrant(roomId, userId, securityStamp, now.Add(TokenLifetime));
        // value：经判断或转换后的单个值。
        return value;
    }

    /// <summary>尝试Get Grant；失败时返回失败状态而不抛出预期外异常。</summary>
    public bool TryGetGrant(
        string token,
        Guid roomId,
        out Guid userId,
        out string securityStamp)
    {
        userId = Guid.Empty;
        securityStamp = string.Empty;
        if (!_grants.TryGetValue(token, out var grant))
        {
            return false;
        }

        if (grant.ExpiresAtUtc <= timeProvider.GetUtcNow())
        {
            _grants.TryRemove(token, out _);
            return false;
        }

        if (grant.RoomId != roomId)
        {
            return false;
        }

        userId = grant.UserId;
        securityStamp = grant.SecurityStamp;
        return true;
    }

    /// <summary>表示Playback Grant相关的数据和职责。</summary>
    /// <summary>执行Playback Grant的具体处理。</summary>
    private sealed record PlaybackGrant(
        Guid RoomId,
        Guid UserId,
        string SecurityStamp,
        DateTimeOffset ExpiresAtUtc);
}
