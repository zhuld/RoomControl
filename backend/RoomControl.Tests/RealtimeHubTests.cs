using System.Text;
using System.Text.Json;
using RoomControl.Api.Realtime;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证纯 WebSocket 实时通道的订阅组投递、载荷格式与慢连接处理。</summary>
public sealed class RealtimeHubTests
{
    /// <summary>订阅教室后能收到事件，消息为 camelCase 的事件信封。</summary>
    [Fact]
    public void SubscribeRoom_ReceivesEventEnvelope()
    {
        var hub = new RealtimeHub();
        var connection = CreateConnection(hub, out _);
        var roomId = Guid.NewGuid();
        hub.SubscribeRoom(connection, roomId);

        var delivered = hub.PublishToRoom(
            roomId,
            RealtimeEvents.JoinStateChanged,
            new { controllerId = Guid.NewGuid(), joinNumber = 6, value = true, lastError = (string?)null });

        Assert.Equal(1, delivered);
        using var message = ReadMessage(connection);
        Assert.Equal("event", message.RootElement.GetProperty("type").GetString());
        Assert.Equal("joinStateChanged", message.RootElement.GetProperty("event").GetString());
        var payload = message.RootElement.GetProperty("payload");
        Assert.Equal(6, payload.GetProperty("joinNumber").GetInt32());
        Assert.True(payload.GetProperty("value").GetBoolean());
        // 载荷中的 null 字段必须保留，前端依赖字段存在性判断空值。
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("lastError").ValueKind);
    }

    /// <summary>没有订阅者时不序列化也不投递。</summary>
    [Fact]
    public void PublishToRoom_WithoutSubscribers_ReturnsZero()
    {
        var hub = new RealtimeHub();
        Assert.Equal(0, hub.PublishToRoom(Guid.NewGuid(), RealtimeEvents.ControllerStatusChanged, new { }));
    }

    /// <summary>未订阅该教室或已退订的连接收不到事件。</summary>
    [Fact]
    public void UnsubscribeRoom_StopsDelivery()
    {
        var hub = new RealtimeHub();
        var connection = CreateConnection(hub, out _);
        var roomId = Guid.NewGuid();
        var otherRoomId = Guid.NewGuid();
        hub.SubscribeRoom(connection, roomId);

        Assert.Equal(0, hub.PublishToRoom(otherRoomId, RealtimeEvents.JoinStateChanged, new { }));
        Assert.Equal(1, hub.PublishToRoom(roomId, RealtimeEvents.JoinStateChanged, new { }));
        Assert.True(connection.Outbound.TryRead(out _));

        hub.UnsubscribeRoom(connection, roomId);
        Assert.Equal(0, hub.PublishToRoom(roomId, RealtimeEvents.JoinStateChanged, new { }));
    }

    /// <summary>中控通讯记录只投递给订阅该中控的连接，字段按驼峰命名序列化。</summary>
    [Fact]
    public void SubscribeTraffic_ReceivesCamelCaseEntry()
    {
        var hub = new RealtimeHub();
        var connection = CreateConnection(hub, out _);
        var controllerId = Guid.NewGuid();
        var entry = new ControllerTrafficEntry(
            controllerId,
            42,
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            "in",
            "摘要",
            "01 02");
        hub.SubscribeTraffic(connection, controllerId);

        Assert.Equal(0, hub.PublishToControllerTraffic(Guid.NewGuid(), entry));
        Assert.Equal(1, hub.PublishToControllerTraffic(controllerId, entry));

        using var message = ReadMessage(connection);
        Assert.Equal("controllerTraffic", message.RootElement.GetProperty("event").GetString());
        var payload = message.RootElement.GetProperty("payload");
        Assert.Equal(controllerId.ToString(), payload.GetProperty("controllerId").GetString());
        Assert.Equal(42, payload.GetProperty("sequence").GetInt64());
        Assert.Equal("in", payload.GetProperty("direction").GetString());
        Assert.Equal("摘要", payload.GetProperty("summary").GetString());
        Assert.Equal("01 02", payload.GetProperty("hex").GetString());
        Assert.True(payload.TryGetProperty("timestampUtc", out _));
    }

    /// <summary>连接断开移除后不再收到任何事件，且所有订阅组都被清理。</summary>
    [Fact]
    public void Remove_StopsDelivery()
    {
        var hub = new RealtimeHub();
        var connection = CreateConnection(hub, out _);
        var roomId = Guid.NewGuid();
        hub.SubscribeRoom(connection, roomId);
        hub.SubscribeTraffic(connection, Guid.NewGuid());

        hub.Remove(connection);

        Assert.Equal(0, hub.ConnectionCount);
        Assert.Equal(0, hub.PublishToRoom(roomId, RealtimeEvents.JoinStateChanged, new { }));
        Assert.Empty(connection.Rooms);
        Assert.Empty(connection.TrafficControllers);
    }

    /// <summary>慢客户端出站队列满时被中止，不影响同一订阅组的其他连接。</summary>
    [Fact]
    public void SlowConsumer_IsAbortedWithoutBlockingOthers()
    {
        var hub = new RealtimeHub();
        var slow = CreateConnection(hub, out var slowAborted);
        var healthy = CreateConnection(hub, out _);
        var roomId = Guid.NewGuid();
        hub.SubscribeRoom(slow, roomId);
        hub.SubscribeRoom(healthy, roomId);

        // 写满有界出站队列。
        var filler = Encoding.UTF8.GetBytes("{}");
        while (slow.TrySend(filler))
        {
        }

        var delivered = hub.PublishToRoom(roomId, RealtimeEvents.JoinStateChanged, new { joinNumber = 1 });

        Assert.Equal(1, delivered);
        Assert.True(slowAborted());
        Assert.True(slow.Aborted.IsCancellationRequested);
        Assert.True(healthy.Outbound.TryRead(out _));
    }

    /// <summary>入站消息配额在窗口内放行固定数量，窗口滚动后恢复额度。</summary>
    [Fact]
    public void MessageBudget_AllowsConfiguredCountPerWindow()
    {
        var budget = new RealtimeMessageBudget();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var index = 0; index < RealtimeMessageBudget.MaxMessagesPerWindow; index++)
        {
            Assert.True(budget.TryConsume(now));
        }

        Assert.False(budget.TryConsume(now));
        Assert.False(budget.TryConsume(now.AddSeconds(RealtimeMessageBudget.WindowSeconds - 1)));
        Assert.True(budget.TryConsume(now.AddSeconds(RealtimeMessageBudget.WindowSeconds)));
    }

    /// <summary>按账号统计活动连接数，不把其他账号的连接计入。</summary>
    [Fact]
    public void CountConnectionsForUser_CountsOnlyMatchingUsername()
    {
        var hub = new RealtimeHub();
        CreateConnection(hub, out _, "ops");
        CreateConnection(hub, out _, "ops");
        CreateConnection(hub, out _, "admin");

        Assert.Equal(2, hub.CountConnectionsForUser("ops"));
        Assert.Equal(1, hub.CountConnectionsForUser("admin"));
        Assert.Equal(0, hub.CountConnectionsForUser("viewer"));
    }

    /// <summary>连接中止只触发一次底层中止回调，可重复调用。</summary>
    [Fact]
    public void Abort_IsIdempotent()
    {
        var hub = new RealtimeHub();
        var aborts = 0;
        var connection = new RealtimeConnection(
            Guid.NewGuid().ToString("N"),
            "ops",
            "stamp",
            null,
            DateTimeOffset.UtcNow,
            () => Interlocked.Increment(ref aborts));
        hub.Add(connection);

        connection.Abort();
        connection.Abort();

        Assert.Equal(1, aborts);
    }

    /// <summary>创建并登记测试连接，输出记录中止回调次数的读取委托。</summary>
    private static RealtimeConnection CreateConnection(
        RealtimeHub hub,
        out Func<bool> wasAborted,
        string username = "ops")
    {
        var aborted = 0;
        var connection = new RealtimeConnection(
            Guid.NewGuid().ToString("N"),
            username,
            "stamp",
            null,
            DateTimeOffset.UtcNow,
            () => Interlocked.Increment(ref aborted));
        hub.Add(connection);
        wasAborted = () => Volatile.Read(ref aborted) > 0;
        return connection;
    }

    /// <summary>读取并解析连接出站队列中的下一条消息。</summary>
    private static JsonDocument ReadMessage(RealtimeConnection connection)
    {
        Assert.True(connection.Outbound.TryRead(out var message));
        Assert.Null(message.CloseCode);
        return JsonDocument.Parse(message.Payload);
    }
}
