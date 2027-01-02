using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Realtime;

/// <summary>
/// 处理 <c>/ws/control</c> 上的纯 WebSocket 实时通道：Cookie 会话认证、房间与中控通讯订阅、
/// 心跳与超时断开。协议见 docs/realtime-protocol.md。
/// </summary>
public sealed class ControlWebSocketHandler(
    RealtimeHub hub,
    RealtimeConnectionRegistry connections,
    RealtimeSessionValidator sessions,
    IServiceScopeFactory scopeFactory,
    ILogger<ControlWebSocketHandler> logger)
{
    /// <summary>单个账号允许同时保持的最大实时连接数，防止单一账号耗尽连接与内存资源。</summary>
    public const int MaxConnectionsPerUser = 32;

    /// <summary>处理一次 WebSocket 升级请求并维持连接直到对端关闭或会话失效。</summary>
    /// <param name="context">当前 HTTP 上下文；调用前已通过 Cookie 认证与授权。</param>
    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // 授权中间件已验证 Cookie；缺少用户名说明身份异常，不予升级。
        var username = context.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // 单账号连接数上限：升级前拒绝，避免单个账号建立大量长连接占用内存与数据库查询。
        if (hub.CountConnectionsForUser(username) >= MaxConnectionsPerUser)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var securityStamp = context.User?.FindFirst(UserService.SecurityStampClaimType)?.Value;
        var sessionIssuedUnix = SessionLifetime.GetIssuedUnix(context.User);
        var connectedAtUtc = DateTimeOffset.UtcNow;
        var connectionId = Guid.NewGuid().ToString("N");
        // 强制断开回调直接中止底层连接，避免长连接在会话失效后继续接收推送。
        var connection = new RealtimeConnection(
            connectionId,
            username,
            securityStamp,
            sessionIssuedUnix,
            connectedAtUtc,
            context.Abort);
        hub.Add(connection);
        connections.Register(connectionId, username, securityStamp, sessionIssuedUnix, connectedAtUtc, connection.Abort);
        try
        {
            // 注册后再校验一次，避免账号在握手校验后、登记前被禁用而漏掉。
            if (!sessions.IsCurrentSession(connection, out _))
            {
                await CloseAsync(socket, RealtimeProtocol.CloseSessionInvalid, "session expired");
                return;
            }

            await RunAsync(context, socket, connection);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            // 客户端断开或请求中止属于正常结束。
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Realtime connection {ConnectionId} failed.", connectionId);
            connection.Abort();
        }
        finally
        {
            connections.Unregister(connectionId);
            hub.Remove(connection);
        }
    }

    /// <summary>并发运行发送与接收循环，任意一侧结束后停止另一侧并清理连接。</summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <param name="socket">已升级的 WebSocket。</param>
    /// <param name="connection">连接状态与出站队列。</param>
    private async Task RunAsync(HttpContext context, WebSocket socket, RealtimeConnection connection)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, connection.Aborted);
        var sendTask = SendLoopAsync(socket, connection, linked.Token);
        var receiveTask = ReceiveLoopAsync(socket, connection, linked.Token);
        var completed = await Task.WhenAny(sendTask, receiveTask);
        if (completed == sendTask && !receiveTask.IsCompleted)
        {
            // 发送端已结束（主动关闭、心跳超时或写入失败）：立即中止接收端。
            connection.Abort();
        }
        else
        {
            // 接收端结束（对端关闭或请求关闭）：留出时间让发送端写出关闭帧或待发消息。
            await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));
            if (sendTask.IsCompletedSuccessfully && socket.State == WebSocketState.CloseSent)
            {
                using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                closeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var buffer = new byte[4096];
                    while (socket.State == WebSocketState.CloseSent)
                    {
                        var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), closeTimeout.Token);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or WebSocketException
                    or IOException or ObjectDisposedException)
                {
                    // 对端未完成关闭握手时仍需继续清理连接。
                }
            }
            connection.Abort();
        }

        try
        {
            await Task.WhenAll(sendTask, receiveTask);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException
            or IOException or ObjectDisposedException)
        {
            // 关闭过程中的取消失败无需上报。
        }
    }

    /// <summary>发送循环：唯一写出 WebSocket 的位置，按顺序发送出站消息与心跳。</summary>
    /// <param name="socket">已升级的 WebSocket。</param>
    /// <param name="connection">连接状态与出站队列。</param>
    /// <param name="cancellationToken">连接级取消令牌。</param>
    private static async Task SendLoopAsync(
        WebSocket socket,
        RealtimeConnection connection,
        CancellationToken cancellationToken)
    {
        var pingInterval = TimeSpan.FromSeconds(RealtimeProtocol.PingIntervalSeconds);
        var clientTimeout = TimeSpan.FromSeconds(RealtimeProtocol.ClientTimeoutSeconds);
        var ping = RealtimeProtocol.SerializePing();
        var lastPingAtUtc = DateTimeOffset.UtcNow;
        while (!cancellationToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            // 到心跳时间：先检查客户端是否已超时未发任何消息，再发送 ping。
            // 持续有出站数据时也要发送心跳，避免只收不发导致连接迟迟得不到客户端存活证据。
            if (now - lastPingAtUtc >= pingInterval)
            {
                if (now - connection.LastReceivedAtUtc > clientTimeout)
                {
                    await CloseAsync(socket, RealtimeProtocol.CloseHeartbeatTimeout, "heartbeat timeout", cancellationToken);
                    return;
                }

                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendAsync(ping, WebSocketMessageType.Text, true, cancellationToken);
                }

                lastPingAtUtc = now;
            }

            // 等待出站消息或下一次心跳；超时只取消本次等待，回到循环顶部发送心跳。
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(pingInterval);
            bool hasMessage;
            try
            {
                hasMessage = await connection.Outbound.WaitToReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (!hasMessage)
            {
                return;
            }

            while (connection.Outbound.TryRead(out var message))
            {
                if (message.CloseCode is { } closeCode)
                {
                    await CloseAsync(socket, closeCode, message.CloseReason ?? string.Empty, cancellationToken);
                    return;
                }

                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendAsync(message.Payload, WebSocketMessageType.Text, true, cancellationToken);
                }
            }
        }
    }

    /// <summary>接收循环：拼装分片文本帧、更新活跃时间并分派协议消息。</summary>
    /// <param name="socket">已升级的 WebSocket。</param>
    /// <param name="connection">连接状态与订阅集合。</param>
    /// <param name="cancellationToken">连接级取消令牌。</param>
    private async Task ReceiveLoopAsync(
        WebSocket socket,
        RealtimeConnection connection,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var budget = new RealtimeMessageBudget();
        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            using var payload = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    connection.RequestClose((int)WebSocketCloseStatus.NormalClosure, string.Empty);
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    connection.RequestClose((int)WebSocketCloseStatus.InvalidMessageType, "text frames only");
                    return;
                }

                payload.Write(buffer, 0, result.Count);
                if (payload.Length > RealtimeProtocol.MaxMessageBytes)
                {
                    connection.RequestClose((int)WebSocketCloseStatus.MessageTooBig, "message too big");
                    return;
                }
            }
            while (!result.EndOfMessage);

            // 任意完整消息都刷新活跃时间，心跳 pong 也走这条路径。
            connection.Touch();
            // 入站消息配额：超出后按策略违规关闭连接，避免高速刷请求放大数据库查询。
            if (!budget.TryConsume(DateTimeOffset.UtcNow))
            {
                connection.RequestClose((int)WebSocketCloseStatus.PolicyViolation, "message rate limit exceeded");
                return;
            }

            var text = Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length);
            if (!HandleMessage(connection, text))
            {
                // 会话失效已请求关闭，停止继续读取。
                return;
            }
        }
    }

    /// <summary>处理一条客户端 JSON 消息。</summary>
    /// <param name="connection">来源连接。</param>
    /// <param name="text">UTF-8 文本消息。</param>
    /// <returns>连接可继续读取时返回 true；已请求关闭时返回 false。</returns>
    private bool HandleMessage(RealtimeConnection connection, string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            Send(connection, RealtimeProtocol.SerializeError(null, "bad_request", "消息不是有效的 JSON。"));
            return true;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                Send(connection, RealtimeProtocol.SerializeError(null, "bad_request", "消息缺少 type 字段。"));
                return true;
            }

            var requestId = root.TryGetProperty("requestId", out var requestIdElement) &&
                requestIdElement.ValueKind == JsonValueKind.String
                    ? requestIdElement.GetString()
                    : null;
            var type = typeElement.GetString();
            switch (type)
            {
                case "ping":
                    Send(connection, RealtimeProtocol.SerializePong(requestId));
                    return true;
                case "pong":
                    return true;
                case "subscribe.room":
                case "unsubscribe.room":
                    return HandleRoomSubscription(connection, root, type, requestId);
                case "subscribe.rooms":
                    return HandleRoomBatchSubscription(connection, root, requestId);
                case "subscribe.traffic":
                case "unsubscribe.traffic":
                    return HandleTrafficSubscription(connection, root, type, requestId);
                default:
                    Send(connection, RealtimeProtocol.SerializeError(requestId, "bad_request", "不支持的实时消息类型。"));
                    return true;
            }
        }
    }

    /// <summary>处理教室订阅或退订；操作前重新校验账号当前会话。</summary>
    /// <param name="connection">来源连接。</param>
    /// <param name="root">消息根元素。</param>
    /// <param name="type">消息类型。</param>
    /// <param name="requestId">请求标识。</param>
    /// <returns>连接可继续读取时返回 true；会话失效已请求关闭时返回 false。</returns>
    private bool HandleRoomSubscription(
        RealtimeConnection connection,
        JsonElement root,
        string type,
        string? requestId)
    {
        if (!TryGetGuid(root, "roomId", out var roomId))
        {
            Send(connection, RealtimeProtocol.SerializeError(requestId, "bad_request", "roomId 不是有效的 GUID。"));
            return true;
        }

        if (!sessions.IsCurrentSession(connection, out _))
        {
            connection.RequestClose(RealtimeProtocol.CloseSessionInvalid, "session expired");
            return false;
        }

        if (type == "subscribe.room")
        {
            // 只允许订阅真实存在的教室：避免任意 GUID 在服务端订阅组与连接集合中无限累积。
            if (!RoomExists(roomId))
            {
                Send(connection, RealtimeProtocol.SerializeError(requestId, "not_found", "教室不存在。"));
                return true;
            }

            hub.SubscribeRoom(connection, roomId);
        }
        else
        {
            hub.UnsubscribeRoom(connection, roomId);
        }

        Send(connection, RealtimeProtocol.SerializeAck(requestId));
        return true;
    }

    /// <summary>处理批量教室订阅；忽略不存在的教室，避免大站点初始化时逐条订阅耗尽消息配额。</summary>
    /// <param name="connection">来源连接。</param>
    /// <param name="root">消息根元素。</param>
    /// <param name="requestId">请求标识。</param>
    /// <returns>连接可继续读取时返回 true；会话失效已请求关闭时返回 false。</returns>
    private bool HandleRoomBatchSubscription(RealtimeConnection connection, JsonElement root, string? requestId)
    {
        if (!TryGetGuidArray(root, "roomIds", out var roomIds))
        {
            Send(connection, RealtimeProtocol.SerializeError(requestId, "bad_request", "roomIds 必须是 GUID 字符串数组。"));
            return true;
        }

        if (roomIds.Count > RealtimeProtocol.MaxRoomIdsPerBatch)
        {
            Send(
                connection,
                RealtimeProtocol.SerializeError(
                    requestId,
                    "bad_request",
                    $"单次最多订阅 {RealtimeProtocol.MaxRoomIdsPerBatch} 个教室。"));
            return true;
        }

        if (!sessions.IsCurrentSession(connection, out _))
        {
            connection.RequestClose(RealtimeProtocol.CloseSessionInvalid, "session expired");
            return false;
        }

        if (roomIds.Count > 0)
        {
            // 一次查询取出全部真实教室主键，只订阅存在的教室，避免任意 GUID 在订阅组中累积。
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var existing = db.Rooms.Select(room => room.Id).ToHashSet();
            foreach (var roomId in roomIds)
            {
                if (existing.Contains(roomId))
                {
                    hub.SubscribeRoom(connection, roomId);
                }
            }
        }

        Send(connection, RealtimeProtocol.SerializeAck(requestId));
        return true;
    }

    /// <summary>判断指定主键的教室是否存在于数据库。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <returns>存在时返回 true。</returns>
    private bool RoomExists(Guid roomId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        return db.Rooms.Any(room => room.Id == roomId);
    }

    /// <summary>判断指定主键的中控是否存在于数据库。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <returns>存在时返回 true。</returns>
    private bool ControllerExists(Guid controllerId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        return db.Controllers.Any(controller => controller.Id == controllerId);
    }

    /// <summary>处理中控通讯订阅或退订；订阅仅限当前角色为管理员的会话。</summary>
    /// <param name="connection">来源连接。</param>
    /// <param name="root">消息根元素。</param>
    /// <param name="type">消息类型。</param>
    /// <param name="requestId">请求标识。</param>
    /// <returns>连接可继续读取时返回 true；会话失效已请求关闭时返回 false。</returns>
    private bool HandleTrafficSubscription(
        RealtimeConnection connection,
        JsonElement root,
        string type,
        string? requestId)
    {
        if (!TryGetGuid(root, "controllerId", out var controllerId))
        {
            Send(connection, RealtimeProtocol.SerializeError(requestId, "bad_request", "controllerId 不是有效的 GUID。"));
            return true;
        }

        if (!sessions.IsCurrentSession(connection, out var role))
        {
            connection.RequestClose(RealtimeProtocol.CloseSessionInvalid, "session expired");
            return false;
        }

        if (type == "subscribe.traffic")
        {
            if (role != UserRole.Admin)
            {
                // 权限不足只回错误消息，不断开连接；与旧 HubException 行为一致。
                Send(connection, RealtimeProtocol.SerializeError(requestId, "forbidden", "只有管理员可以查看通讯数据。"));
                return true;
            }

            // 只允许订阅真实存在的中控，避免任意 GUID 在服务端订阅组中无限累积。
            if (!ControllerExists(controllerId))
            {
                Send(connection, RealtimeProtocol.SerializeError(requestId, "not_found", "中控不存在。"));
                return true;
            }

            // 标记为管理员订阅，账号降权后由定期复核立即断开。
            connections.RequireAdmin(connection.ConnectionId);
            hub.SubscribeTraffic(connection, controllerId);
        }
        else
        {
            hub.UnsubscribeTraffic(connection, controllerId);
        }

        Send(connection, RealtimeProtocol.SerializeAck(requestId));
        return true;
    }

    /// <summary>把消息放入连接出站队列；队列不可写时直接中止连接。</summary>
    /// <param name="connection">目标连接。</param>
    /// <param name="payload">已序列化消息。</param>
    private static void Send(RealtimeConnection connection, byte[] payload)
    {
        if (!connection.TrySend(payload))
        {
            connection.Abort();
        }
    }

    /// <summary>从消息根元素读取指定名称的 GUID 字段。</summary>
    /// <param name="root">消息根元素。</param>
    /// <param name="name">字段名。</param>
    /// <param name="value">解析成功时输出 GUID。</param>
    /// <returns>字段存在、为字符串且可解析为 GUID 时返回 true。</returns>
    private static bool TryGetGuid(JsonElement root, string name, out Guid value)
    {
        value = Guid.Empty;
        return root.TryGetProperty(name, out var element) &&
            element.ValueKind == JsonValueKind.String &&
            Guid.TryParse(element.GetString(), out value);
    }

    /// <summary>从消息根元素读取指定名称的 GUID 数组字段。</summary>
    /// <param name="root">消息根元素。</param>
    /// <param name="name">字段名。</param>
    /// <param name="values">解析成功时输出 GUID 列表。</param>
    /// <returns>字段存在且全部元素都是可解析为 GUID 的字符串时返回 true。</returns>
    private static bool TryGetGuidArray(JsonElement root, string name, out List<Guid> values)
    {
        values = [];
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var value))
            {
                return false;
            }

            values.Add(value);
        }

        return true;
    }

    /// <summary>发送 WebSocket 关闭帧；对端已断开时静默忽略。</summary>
    /// <param name="socket">目标 WebSocket。</param>
    /// <param name="closeCode">关闭码，可大于 4000。</param>
    /// <param name="reason">关闭原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task CloseAsync(
        WebSocket socket,
        int closeCode,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            await socket.CloseOutputAsync((WebSocketCloseStatus)closeCode, reason, cancellationToken);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException
            or ObjectDisposedException)
        {
            // 对端已断开时不阻断清理。
        }
    }
}
