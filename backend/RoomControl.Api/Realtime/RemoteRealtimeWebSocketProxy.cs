using System.Net.WebSockets;
using RoomControl.Api.Services;

namespace RoomControl.Api.Realtime;

/// <summary>将同源实时连接转发至独立宿主，同时保留 API 侧的会话撤销能力。</summary>
public sealed class RemoteRealtimeWebSocketProxy(
    IConfiguration configuration,
    RealtimeConnectionRegistry connections,
    RealtimeSessionValidator sessions,
    ILogger<RemoteRealtimeWebSocketProxy> logger)
{
    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var username = context.User.Identity?.Name;
        if (string.IsNullOrEmpty(username))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var connectionId = Guid.NewGuid().ToString("N");
        var securityStamp = context.User.FindFirst(UserService.SecurityStampClaimType)?.Value;
        var issued = SessionLifetime.GetIssuedUnix(context.User);
        var connectedAt = DateTimeOffset.UtcNow;
        var connection = new RealtimeConnection(connectionId, username, securityStamp, issued, connectedAt, context.Abort);
        connections.Register(connectionId, username, securityStamp, issued, connectedAt, context.Abort);
        try
        {
            if (!sessions.IsCurrentSession(connection, out _))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var endpoint = RealtimeHostConfiguration.ResolveEndpoint(configuration);
            var target = new UriBuilder(endpoint)
            {
                Scheme = endpoint.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                Path = RealtimeProtocol.Path
            }.Uri;
            using var upstream = new ClientWebSocket();
            upstream.Options.Proxy = null;
            upstream.Options.SetRequestHeader("Cookie", context.Request.Headers.Cookie.ToString());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await upstream.ConnectAsync(target, timeout.Token);
            }
            catch (Exception exception) when (exception is WebSocketException or HttpRequestException or OperationCanceledException)
            {
                if (!context.RequestAborted.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Unable to connect to the realtime host.");
                    context.Response.StatusCode = StatusCodes.Status502BadGateway;
                }
                return;
            }

            using var downstream = await context.WebSockets.AcceptWebSocketAsync();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var toUpstream = ForwardAsync(downstream, upstream, linked.Token);
            var toClient = ForwardAsync(upstream, downstream, linked.Token);
            try
            {
                var completed = await Task.WhenAny(toUpstream, toClient);
                if (completed.IsCompletedSuccessfully)
                {
                    await Task.WhenAny(Task.WhenAll(toUpstream, toClient), Task.Delay(TimeSpan.FromSeconds(2)));
                }
                linked.Cancel();
                await Task.WhenAll(toUpstream, toClient);
            }
            catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or IOException)
            {
                logger.LogDebug(exception, "Realtime proxy connection {ConnectionId} closed.", connectionId);
            }
        }
        finally
        {
            connections.Unregister(connectionId);
        }
    }

    private static async Task ForwardAsync(WebSocket source, WebSocket destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await source.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (destination.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await destination.CloseOutputAsync(
                        result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                        result.CloseStatusDescription,
                        cancellationToken);
                }
                return;
            }

            await destination.SendAsync(
                new ArraySegment<byte>(buffer, 0, result.Count),
                result.MessageType,
                result.EndOfMessage,
                cancellationToken);
        }
    }
}
