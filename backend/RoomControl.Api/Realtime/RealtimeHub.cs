using System.Collections.Concurrent;
using RoomControl.Api.Services;

namespace RoomControl.Api.Realtime;

/// <summary>维护实时连接、教室与中控通讯订阅组，并把事件序列化后投递到订阅连接的有界出站队列。</summary>
public sealed class RealtimeHub
{
    /// <summary>当前登记的活动连接，键为服务端生成的连接标识。</summary>
    private readonly ConcurrentDictionary<string, RealtimeConnection> _connections = new(StringComparer.Ordinal);

    /// <summary>教室主键到订阅连接标识集合的映射。</summary>
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _roomGroups = new();

    /// <summary>中控主键到订阅连接标识集合的映射（仅管理员）。</summary>
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _trafficGroups = new();

    /// <summary>当前登记的活动连接数量。</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>统计指定账号当前登记的活动连接数量，用于限制单账号并发连接数。</summary>
    /// <param name="username">规范化用户名。</param>
    /// <returns>该账号当前的活动连接数。</returns>
    public int CountConnectionsForUser(string username)
    {
        var count = 0;
        foreach (var connection in _connections.Values)
        {
            if (string.Equals(connection.Username, username, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>登记一条新建立的连接。</summary>
    /// <param name="connection">已构造的连接描述。</param>
    /// <returns>连接标识尚未存在时返回 true。</returns>
    public bool Add(RealtimeConnection connection) =>
        _connections.TryAdd(connection.ConnectionId, connection);

    /// <summary>连接断开后移除登记与全部订阅，并结束出站队列。</summary>
    /// <param name="connection">已断开的连接。</param>
    public void Remove(RealtimeConnection connection)
    {
        _connections.TryRemove(connection.ConnectionId, out _);
        foreach (var roomId in connection.Rooms.Keys)
        {
            UnsubscribeRoom(connection, roomId);
        }

        foreach (var controllerId in connection.TrafficControllers.Keys)
        {
            UnsubscribeTraffic(connection, controllerId);
        }

        connection.CompleteOutbound();
    }

    /// <summary>把连接加入指定教室的订阅组。</summary>
    /// <param name="connection">活动连接。</param>
    /// <param name="roomId">教室主键。</param>
    public void SubscribeRoom(RealtimeConnection connection, Guid roomId)
    {
        if (!_connections.ContainsKey(connection.ConnectionId))
        {
            return;
        }

        connection.Rooms[roomId] = 0;
        GroupFor(_roomGroups, roomId)[connection.ConnectionId] = 0;
    }

    /// <summary>把连接移出指定教室的订阅组。</summary>
    /// <param name="connection">活动连接。</param>
    /// <param name="roomId">教室主键。</param>
    public void UnsubscribeRoom(RealtimeConnection connection, Guid roomId)
    {
        connection.Rooms.TryRemove(roomId, out _);
        if (_roomGroups.TryGetValue(roomId, out var group))
        {
            group.TryRemove(connection.ConnectionId, out _);
            // 空组保留，避免删除与并发订阅竞争导致订阅丢失；数量受教室总数限制。
        }
    }

    /// <summary>把连接加入指定中控的通讯订阅组。</summary>
    /// <param name="connection">活动连接。</param>
    /// <param name="controllerId">中控主键。</param>
    public void SubscribeTraffic(RealtimeConnection connection, Guid controllerId)
    {
        if (!_connections.ContainsKey(connection.ConnectionId))
        {
            return;
        }

        connection.TrafficControllers[controllerId] = 0;
        GroupFor(_trafficGroups, controllerId)[connection.ConnectionId] = 0;
    }

    /// <summary>把连接移出指定中控的通讯订阅组。</summary>
    /// <param name="connection">活动连接。</param>
    /// <param name="controllerId">中控主键。</param>
    public void UnsubscribeTraffic(RealtimeConnection connection, Guid controllerId)
    {
        connection.TrafficControllers.TryRemove(controllerId, out _);
        if (_trafficGroups.TryGetValue(controllerId, out var group))
        {
            group.TryRemove(connection.ConnectionId, out _);
        }
    }

    /// <summary>向订阅指定教室的连接推送一个事件；无订阅者时跳过序列化。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="eventName">事件名。</param>
    /// <param name="payload">事件载荷。</param>
    /// <returns>实际入队成功的连接数。</returns>
    public int PublishToRoom(Guid roomId, string eventName, object payload)
    {
        if (!_roomGroups.TryGetValue(roomId, out var group) || group.IsEmpty)
        {
            return 0;
        }

        return Deliver(group, RealtimeProtocol.SerializeEvent(eventName, payload));
    }

    /// <summary>向订阅指定中控通讯的管理员连接推送一条通讯记录。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="entry">通讯记录。</param>
    /// <returns>实际入队成功的连接数。</returns>
    public int PublishToControllerTraffic(Guid controllerId, ControllerTrafficEntry entry)
    {
        if (!_trafficGroups.TryGetValue(controllerId, out var group) || group.IsEmpty)
        {
            return 0;
        }

        return Deliver(group, RealtimeProtocol.SerializeEvent(RealtimeEvents.ControllerTraffic, entry));
    }

    /// <summary>向订阅组内全部连接投递同一条已序列化消息。</summary>
    /// <param name="group">订阅连接标识集合。</param>
    /// <param name="message">已序列化的 UTF-8 JSON 消息。</param>
    /// <returns>实际入队成功的连接数。</returns>
    private int Deliver(ConcurrentDictionary<string, byte> group, ReadOnlyMemory<byte> message)
    {
        var delivered = 0;
        foreach (var connectionId in group.Keys)
        {
            if (!_connections.TryGetValue(connectionId, out var connection))
            {
                continue;
            }

            if (connection.TrySend(message))
            {
                delivered++;
            }
            else
            {
                // 慢客户端队列已满：断开连接让它重连后走快照校准，避免持续阻塞发布方。
                connection.Abort();
            }
        }

        return delivered;
    }

    /// <summary>读取或创建指定主键对应的订阅连接集合。</summary>
    /// <param name="groups">订阅组映射。</param>
    /// <param name="key">教室或中控主键。</param>
    /// <returns>非空的连接标识集合。</returns>
    private static ConcurrentDictionary<string, byte> GroupFor(
        ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> groups,
        Guid key) =>
        groups.GetOrAdd(key, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
}
