using System.Collections.Concurrent;

namespace RoomControl.Api.Services;

/// <summary>
/// 跟踪当前活动的 SignalR 连接及其权限要求；账号被禁用、删除、降权或改密后立即断开连接，
/// 避免已建立的长连接继续接收受限推送。
/// </summary>
public sealed class RealtimeConnectionRegistry
{
    private sealed class ConnectionEntry(string username, string? securityStamp, Action abort)
    {
        private volatile bool _requiresAdmin;

        public string Username { get; } = username;

        public string? SecurityStamp { get; } = securityStamp;

        public Action Abort { get; } = abort;

        public bool RequiresAdmin
        {
            get => _requiresAdmin;
            set => _requiresAdmin = value;
        }
    }

    private readonly ConcurrentDictionary<string, ConnectionEntry> _connections = new(StringComparer.Ordinal);

    /// <summary>当前登记的活动连接数量。</summary>
    public int Count => _connections.Count;

    /// <summary>登记一条新建立的 Hub 连接。</summary>
    public void Register(string connectionId, string username, string? securityStamp, Action abort) =>
        _connections[connectionId] = new ConnectionEntry(username, securityStamp, abort);

    /// <summary>连接断开后移除登记。</summary>
    public void Unregister(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>标记连接订阅了仅管理员可见的数据，账号降权后需要断开。</summary>
    public void RequireAdmin(string connectionId)
    {
        if (_connections.TryGetValue(connectionId, out var entry))
        {
            entry.RequiresAdmin = true;
        }
    }

    /// <summary>断开指定账号的全部活动连接。</summary>
    public int RevokeUser(string username)
    {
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

        return revoked;
    }

    /// <summary>按当前会话状态清理失效或权限不足的连接。</summary>
    public int RemoveInvalid(Func<string, string?, (bool IsValid, bool IsAdmin)> validate)
    {
        var removedCount = 0;
        foreach (var (connectionId, entry) in _connections)
        {
            var (isValid, isAdmin) = validate(entry.Username, entry.SecurityStamp);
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

        return removedCount;
    }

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
