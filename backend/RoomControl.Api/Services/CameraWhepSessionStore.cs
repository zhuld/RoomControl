using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace RoomControl.Api.Services;

/// <summary>
/// 内存中的 WHEP 会话映射：浏览器只拿到本服务的临时会话 Id，
/// 关闭播放时由服务端转发 DELETE 到 MediaMTX，避免暴露上游会话地址与播放令牌。
/// </summary>
public sealed class CameraWhepSessionStore(TimeProvider timeProvider)
{
    /// <summary>内存中会话条目的软上限，防止异常退出导致无限增长。</summary>
    private const int MaxSessions = 4096;
    /// <summary>会话映射最长保留时间，超时后惰性清理。</summary>
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    /// <summary>线程安全的会话字典，键为随机生成的会话 Id。</summary>
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);

    /// <summary>为指定教室与 MediaMTX 上游会话地址签发本地会话 Id。</summary>
    public string Issue(Guid roomId, Uri upstreamUrl)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (key, entry) in _sessions)
        {
            if (entry.ExpiresAtUtc <= now)
            {
                _sessions.TryRemove(key, out _);
            }
        }

        if (_sessions.Count >= MaxSessions)
        {
            foreach (var (key, _) in _sessions
                         .OrderBy(item => item.Value.ExpiresAtUtc)
                         .Take(_sessions.Count - MaxSessions + 1)
                         .ToArray())
            {
                _sessions.TryRemove(key, out _);
            }
        }

        var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        _sessions[sessionId] = new SessionEntry(roomId, upstreamUrl, now.Add(SessionLifetime));
        return sessionId;
    }

    /// <summary>按教室与会话 Id 取出并移除上游会话地址；不存在、已过期或教室不匹配时返回 false。</summary>
    public bool TryTake(Guid roomId, string sessionId, out Uri? upstreamUrl)
    {
        upstreamUrl = null;
        if (!_sessions.TryRemove(sessionId, out var entry))
        {
            return false;
        }

        if (entry.ExpiresAtUtc <= timeProvider.GetUtcNow() || entry.RoomId != roomId)
        {
            return false;
        }

        upstreamUrl = entry.UpstreamUrl;
        return true;
    }

    /// <summary>会话映射记录。</summary>
    private sealed record SessionEntry(Guid RoomId, Uri UpstreamUrl, DateTimeOffset ExpiresAtUtc);
}
