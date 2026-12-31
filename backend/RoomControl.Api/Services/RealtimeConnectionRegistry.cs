using System.Collections.Concurrent;

namespace RoomControl.Api.Services;

/// <summary>
/// 跟踪当前活动的 SignalR 连接及其权限要求；账号被禁用、删除、降权或改密后立即断开连接，
/// 避免已建立的长连接继续接收受限推送。
/// </summary>
public sealed class RealtimeConnectionRegistry
{
    /// <summary>单个 Hub 连接的登记项：所属账号、安全戳、会话签发时间、连接时间、中止回调与管理员权限要求。</summary>
    private sealed class ConnectionEntry(
        string username,
        string? securityStamp,
        long? sessionIssuedUnix,
        DateTimeOffset connectedAtUtc,
        Action abort)
    {
        /// <summary>连接是否订阅了仅管理员可见的数据；volatile 保证并发读写的可见性。</summary>
        private volatile bool _requiresAdmin;

        /// <summary>连接所属的规范化用户名。</summary>
        public string Username { get; } = username;

        /// <summary>建立连接时的账号安全戳，用于密码变更或会话失效后判定连接过期。</summary>
        public string? SecurityStamp { get; } = securityStamp;

        /// <summary>建立连接时 Cookie 中的会话签发时间（Unix 秒），用于复核绝对会话寿命。</summary>
        public long? SessionIssuedUnix { get; } = sessionIssuedUnix;

        /// <summary>连接建立时间（UTC），用于限制长连接最长存活时间。</summary>
        public DateTimeOffset ConnectedAtUtc { get; } = connectedAtUtc;

        /// <summary>强制断开该 Hub 连接的回调。</summary>
        public Action Abort { get; } = abort;

        /// <summary>是否要求账号保持管理员角色；可在连接生命周期内并发更新。</summary>
        public bool RequiresAdmin
        {
            get => _requiresAdmin;
            set => _requiresAdmin = value;
        }
    }

    // 连接 ID 到登记项的并发映射，支持连接建立/断开与后台复核同时进行。
    private readonly ConcurrentDictionary<string, ConnectionEntry> _connections = new(StringComparer.Ordinal);

    /// <summary>当前登记的活动连接数量。</summary>
    public int Count => _connections.Count;

    /// <summary>登记一条新建立的 Hub 连接。</summary>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    /// <param name="username">连接所属用户名。</param>
    /// <param name="securityStamp">建立连接时的账号安全戳，可为空表示兼容旧连接。</param>
    /// <param name="sessionIssuedUnix">Cookie 中的会话签发时间（Unix 秒），可为空表示旧版 Cookie。</param>
    /// <param name="connectedAtUtc">连接建立时间（UTC）。</param>
    /// <param name="abort">强制断开该连接的回调。</param>
    public void Register(
        string connectionId,
        string username,
        string? securityStamp,
        long? sessionIssuedUnix,
        DateTimeOffset connectedAtUtc,
        Action abort) =>
        _connections[connectionId] = new ConnectionEntry(
            username, securityStamp, sessionIssuedUnix, connectedAtUtc, abort);

    /// <summary>连接断开后移除登记。</summary>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    public void Unregister(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>标记连接订阅了仅管理员可见的数据，账号降权后需要断开。</summary>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    public void RequireAdmin(string connectionId)
    {
        if (_connections.TryGetValue(connectionId, out var entry))
        {
            entry.RequiresAdmin = true;
        }
    }

    /// <summary>断开指定账号的全部活动连接。</summary>
    /// <param name="username">要吊销连接的用户名。</param>
    /// <returns>本次实际断开并移除的连接数。</returns>
    public int RevokeUser(string username)
    {
        // 统计实际被本次移除的连接；并发断开时可能已被其他路径移出。
        var revoked = 0;
        foreach (var (connectionId, entry) in _connections)
        {
            if (!string.Equals(entry.Username, username, StringComparison.Ordinal))
            {
                continue;
            }

            if (_connections.TryRemove(connectionId, out var removed))
            {
                TryAbort(removed);
                revoked++;
            }
        }

        // 返回本次吊销的连接总数。
        return revoked;
    }

    /// <summary>按当前会话状态清理失效或权限不足的连接。</summary>
    /// <param name="validate">按用户名、安全戳、会话签发时间与连接建立时间返回是否有效、是否仍为管理员的校验委托。</param>
    /// <returns>本轮实际清理并断开的连接数。</returns>
    public int RemoveInvalid(
        Func<string, string?, long?, DateTimeOffset, (bool IsValid, bool IsAdmin)> validate)
    {
        // 统计本轮清理的连接数。
        var removedCount = 0;
        foreach (var (connectionId, entry) in _connections)
        {
            var (isValid, isAdmin) = validate(
                entry.Username, entry.SecurityStamp, entry.SessionIssuedUnix, entry.ConnectedAtUtc);
            if (isValid && (!entry.RequiresAdmin || isAdmin))
            {
                continue;
            }

            if (_connections.TryRemove(connectionId, out var stale))
            {
                TryAbort(stale);
                removedCount++;
            }
        }

        // 返回本轮清理的连接总数。
        return removedCount;
    }

    /// <summary>执行中止回调；连接可能已同时断开，忽略中止过程中的异常。</summary>
    private static void TryAbort(ConnectionEntry entry)
    {
        try
        {
            entry.Abort();
        }
        catch (Exception)
        {
            // 连接可能已同时断开，忽略中止异常。
        }
    }
}
