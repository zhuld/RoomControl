using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace RoomControl.Api.Services;

/// <summary>
/// 内存中的 WHEP 会话映射：浏览器只拿到本服务的临时会话 Id，
/// 关闭播放时由服务端转发 DELETE 到 MediaMTX，避免暴露上游会话地址与播放令牌。
/// 会话绑定教室与创建者，并限制单用户并发会话数量，防止挤占他人会话或耗尽资源。
/// </summary>
public sealed class CameraWhepSessionStore(TimeProvider timeProvider)
{
    /// <summary>内存中会话条目的全局软上限，防止异常退出导致无限增长。</summary>
    private const int MaxSessions = 4096;
    /// <summary>单个账号允许同时保留的 WHEP 会话数量上限。</summary>
    private const int MaxSessionsPerUser = 8;
    /// <summary>会话映射最长保留时间，超时后惰性清理。</summary>
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    /// <summary>线程安全的会话字典，键为随机生成的会话 Id。</summary>
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);

    /// <summary>
    /// 为指定教室、用户与 MediaMTX 上游会话地址签发本地会话 Id。
    /// 单用户超过并发上限时淘汰该用户最早的会话并通过 <paramref name="evictedUrls"/> 返回以便关闭上游。
    /// 全局容量已满且无本用户会话可淘汰时返回 <c>null</c>，不会挤占其他用户的会话。
    /// </summary>
    public string? TryIssue(
        Guid roomId,
        Guid userId,
        Uri upstreamUrl,
        out IReadOnlyList<Uri> evictedUrls)
    {
        var now = timeProvider.GetUtcNow();
        var evicted = new List<Uri>();
        foreach (var (key, entry) in _sessions)
        {
            if (entry.ExpiresAtUtc <= now)
            {
                // 过期条目已超过会话最长保留时间，只需从本地映射清理，不再逐个等待上游关闭。
                _sessions.TryRemove(new KeyValuePair<string, SessionEntry>(key, entry));
            }
        }

        var ownSessions = _sessions
            .Where(item => item.Value.UserId == userId)
            .OrderBy(item => item.Value.IssuedAtUtc)
            .ToArray();
        // 同一用户超过并发上限时只淘汰该用户最早的会话，并返回其上游地址供调用方关闭。
        foreach (var item in ownSessions.Take(Math.Max(0, ownSessions.Length - MaxSessionsPerUser + 1)))
        {
            if (_sessions.TryRemove(new KeyValuePair<string, SessionEntry>(item.Key, item.Value)))
            {
                evicted.Add(item.Value.UpstreamUrl);
            }
        }

        if (_sessions.Count >= MaxSessions)
        {
            evictedUrls = evicted;
            return null;
        }

        var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        _sessions[sessionId] = new SessionEntry(roomId, userId, upstreamUrl, now, now.Add(SessionLifetime));
        evictedUrls = evicted;
        return sessionId;
    }

    /// <summary>
    /// 按教室、会话 Id 与当前用户取出并删除上游会话地址；
    /// 不存在、已过期、教室不匹配或非创建者（且非管理员）时返回 false，且不会误删映射。
    /// </summary>
    public bool TryTake(
        Guid roomId,
        Guid userId,
        bool isAdmin,
        string sessionId,
        out Uri? upstreamUrl)
    {
        upstreamUrl = null;
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return false;
        }

        if (entry.ExpiresAtUtc <= timeProvider.GetUtcNow())
        {
            _sessions.TryRemove(new KeyValuePair<string, SessionEntry>(sessionId, entry));
            return false;
        }

        if (entry.RoomId != roomId || (!isAdmin && entry.UserId != userId))
        {
            return false;
        }

        if (!_sessions.TryRemove(new KeyValuePair<string, SessionEntry>(sessionId, entry)))
        {
            return false;
        }

        upstreamUrl = entry.UpstreamUrl;
        return true;
    }

    /// <summary>会话映射记录。</summary>
    private sealed record SessionEntry(
        Guid RoomId,
        Guid UserId,
        Uri UpstreamUrl,
        DateTimeOffset IssuedAtUtc,
        DateTimeOffset ExpiresAtUtc);
}
