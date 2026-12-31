using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace RoomControl.Api.Services;

/// <summary>内存中的临时播放授权令牌存储；令牌绑定教室与登录账号，并随安全戳变更而失效。</summary>
public sealed class MediaMtxPlaybackTokenStore(TimeProvider timeProvider)
{
    /// <summary>播放令牌有效期（8 小时），由注入的 TimeProvider 计算过期时间。</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(8);
    /// <summary>内存中播放授权条目的软上限；达到上限时清理过期或最早过期的条目，防止长期运行无限增长。</summary>
    private const int MaxGrants = 4096;
    /// <summary>线程安全的令牌字典，键为 URL 安全的随机令牌，值为授权信息。</summary>
    private readonly ConcurrentDictionary<string, PlaybackGrant> _grants = new(StringComparer.Ordinal);

    /// <summary>为指定教室与登录用户签发播放令牌，并顺带清理已过期条目。</summary>
    /// <param name="roomId">令牌允许访问的教室主键。</param>
    /// <param name="userId">签发令牌的用户主键。</param>
    /// <param name="securityStamp">签发时用户的安全戳，用于播放时复核账号状态。</param>
    /// <returns>不可预测的 URL 安全令牌字符串。</returns>
    /// <remarks>令牌由 32 字节密码学随机数按 Base64Url 编码生成，有效期 8 小时；过期令牌在签发和校验时惰性清理。</remarks>
    public string Issue(Guid roomId, Guid userId, string securityStamp)
    {
        // 以当前 UTC 时间计算过期时刻。
        var now = timeProvider.GetUtcNow();
        // 签发前清理过期令牌，无需额外后台定时器。
        foreach (var (token, grant) in _grants)
        {
            if (grant.ExpiresAtUtc <= now)
            {
                _grants.TryRemove(token, out _);
            }
        }

        // 过期清理后仍达到容量上限时淘汰最早过期的少量条目，保证单实例内存占用有界。
        if (_grants.Count >= MaxGrants)
        {
            foreach (var (token, _) in _grants
                         .OrderBy(item => item.Value.ExpiresAtUtc)
                         .Take(_grants.Count - MaxGrants + 1)
                         .ToArray())
            {
                _grants.TryRemove(token, out _);
            }
        }

        // 32 字节密码学随机数并转为 URL 安全的 Base64Url 字符串。
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        _grants[value] = new PlaybackGrant(roomId, userId, securityStamp, now.Add(TokenLifetime));
        return value;
    }

    /// <summary>校验播放令牌是否有效、未过期且匹配指定教室。</summary>
    /// <param name="token">待校验的播放令牌。</param>
    /// <param name="roomId">请求访问的教室主键。</param>
    /// <param name="userId">校验成功时输出令牌所属用户主键。</param>
    /// <param name="securityStamp">校验成功时输出签发时的安全戳，用于复核账号是否仍有效。</param>
    /// <returns>令牌存在、未过期且教室匹配时返回 true。</returns>
    /// <remarks>过期令牌会被移除并返回 false；令牌与教室绑定，不能跨教室复用。</remarks>
    public bool TryGetGrant(
        string token,
        Guid roomId,
        out Guid userId,
        out string securityStamp)
    {
        userId = Guid.Empty;
        securityStamp = string.Empty;
        // 并发安全读取；不存在直接失败。
        if (!_grants.TryGetValue(token, out var grant))
        {
            return false;
        }

        // 过期即移除，防止令牌被重放。
        if (grant.ExpiresAtUtc <= timeProvider.GetUtcNow())
        {
            _grants.TryRemove(token, out _);
            return false;
        }

        // 令牌与请求教室绑定，必须完全一致。
        if (grant.RoomId != roomId)
        {
            return false;
        }

        userId = grant.UserId;
        securityStamp = grant.SecurityStamp;
        return true;
    }

    /// <summary>播放授权记录。</summary>
    /// <param name="RoomId">允许访问的教室主键。</param>
    /// <param name="UserId">签发用户主键。</param>
    /// <param name="SecurityStamp">签发时的用户安全戳。</param>
    /// <param name="ExpiresAtUtc">过期时间（UTC）。</param>
    private sealed record PlaybackGrant(
        Guid RoomId,
        Guid UserId,
        string SecurityStamp,
        DateTimeOffset ExpiresAtUtc);
}
