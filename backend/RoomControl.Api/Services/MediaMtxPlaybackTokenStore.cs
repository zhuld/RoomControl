using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>内存中的临时播放授权令牌存储；令牌绑定教室与登录账号，并随安全戳变更而失效。</summary>
public sealed class MediaMtxPlaybackTokenStore
{
    /// <summary>内存中播放授权条目的全局上限；达到上限时不再挤占其他用户的令牌。</summary>
    private const int MaxGrants = 4096;
    /// <summary>单个账号允许同时保留的令牌数量上限；超出时只淘汰该账号最早的令牌。</summary>
    private const int MaxGrantsPerUser = 16;
    /// <summary>令牌默认有效期（分钟）；可通过 Camera:MediaMtx:PlaybackTokenLifetimeMinutes 调整。</summary>
    private const int DefaultLifetimeMinutes = 60;
    /// <summary>注入的时间提供器，便于测试控制过期时间。</summary>
    private readonly TimeProvider _timeProvider;
    /// <summary>当前配置的播放令牌有效期。</summary>
    private readonly TimeSpan _tokenLifetime;
    /// <summary>线程安全的令牌字典，键为 URL 安全的随机令牌，值为授权信息。</summary>
    private readonly ConcurrentDictionary<string, PlaybackGrant> _grants = new(StringComparer.Ordinal);

    /// <summary>创建播放令牌存储，并按配置限制令牌最长有效期（1–480 分钟）。</summary>
    public MediaMtxPlaybackTokenStore(TimeProvider timeProvider, IConfiguration? configuration = null)
    {
        _timeProvider = timeProvider;
        var minutes = configuration?.GetValue(
            "Camera:MediaMtx:PlaybackTokenLifetimeMinutes", DefaultLifetimeMinutes) ?? DefaultLifetimeMinutes;
        _tokenLifetime = TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 480));
    }

    /// <summary>为指定教室与登录用户签发播放令牌，并顺带清理已过期条目。</summary>
    /// <param name="roomId">令牌允许访问的教室主键。</param>
    /// <param name="userId">签发令牌的用户主键。</param>
    /// <param name="securityStamp">签发时用户的安全戳，用于播放时复核账号状态。</param>
    /// <returns>不可预测的 URL 安全令牌字符串。</returns>
    /// <remarks>令牌由 32 字节密码学随机数按 Base64Url 编码生成，默认有效期 60 分钟；过期令牌在签发和校验时惰性清理。</remarks>
    public string Issue(Guid roomId, Guid userId, string securityStamp)
    {
        // 以当前 UTC 时间计算过期时刻。
        var now = _timeProvider.GetUtcNow();
        // 签发前清理过期令牌，无需额外后台定时器。
        foreach (var (token, grant) in _grants)
        {
            if (grant.ExpiresAtUtc <= now)
            {
                _grants.TryRemove(token, out _);
            }
        }

        // 单账号令牌过多时优先淘汰该账号自己的最早条目，避免单个操作员挤出其他用户的令牌。
        var ownGrants = _grants
            .Where(item => item.Value.UserId == userId)
            .OrderBy(item => item.Value.ExpiresAtUtc)
            .ToArray();
        foreach (var item in ownGrants.Take(Math.Max(0, ownGrants.Length - MaxGrantsPerUser + 1)))
        {
            _grants.TryRemove(item.Key, out _);
        }

        // 全局容量仍已满时拒绝签发，绝不再淘汰其他账号的令牌。
        if (_grants.Count >= MaxGrants)
        {
            throw new ConflictException("播放令牌数量已达上限，请稍后重试。");
        }

        // 32 字节密码学随机数并转为 URL 安全的 Base64Url 字符串。
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        _grants[value] = new PlaybackGrant(roomId, userId, securityStamp, now.Add(_tokenLifetime));
        return value;
    }

    /// <summary>校验播放令牌是否有效、未过期且匹配指定教室。</summary>
    /// <param name="token">待校验的令牌。</param>
    /// <param name="roomId">请求访问的教室主键。</param>
    /// <param name="userId">校验成功时输出令牌所属用户主键。</param>
    /// <param name="securityStamp">校验成功时输出签发时的安全戳，用于复核账号是否仍有效。</param>
    /// <returns>令牌存在、未过期且教室匹配时返回 true。</returns>
    /// <remarks>过期令牌会被删除并返回 false；令牌与教室绑定，不能跨教室复用。</remarks>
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

        // 过期即删除，防止令牌被重放。
        if (grant.ExpiresAtUtc <= _timeProvider.GetUtcNow())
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

    /// <summary>立即吊销指定令牌（例如 WHEP 建立失败时回收本次签发的令牌）。</summary>
    /// <param name="token">要吊销的令牌。</param>
    public void Revoke(string token)
    {
        if (!string.IsNullOrEmpty(token))
        {
            _grants.TryRemove(token, out _);
        }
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
