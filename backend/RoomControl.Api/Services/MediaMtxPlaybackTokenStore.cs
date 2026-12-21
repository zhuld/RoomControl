using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace RoomControl.Api.Services;

/// <summary>Stores expiring playback grants scoped to a room and authenticated account.</summary>
public sealed class MediaMtxPlaybackTokenStore(TimeProvider timeProvider)
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(8);
    private readonly ConcurrentDictionary<string, PlaybackGrant> _grants = new(StringComparer.Ordinal);

    public string Issue(Guid roomId, Guid userId, string securityStamp)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (token, grant) in _grants)
        {
            if (grant.ExpiresAtUtc <= now)
            {
                _grants.TryRemove(token, out _);
            }
        }

        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        _grants[value] = new PlaybackGrant(roomId, userId, securityStamp, now.Add(TokenLifetime));
        return value;
    }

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

    private sealed record PlaybackGrant(
        Guid RoomId,
        Guid UserId,
        string SecurityStamp,
        DateTimeOffset ExpiresAtUtc);
}
