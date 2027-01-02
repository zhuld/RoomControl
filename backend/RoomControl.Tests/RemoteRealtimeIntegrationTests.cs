using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Realtime;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

[Collection(ApiIntegrationCollection.Name)]
public sealed class RemoteRealtimeIntegrationTests
{
    [Fact]
    public async Task RemoteHost_AuthenticatesForwardsEventsAndRevokesConnections()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var endpoint = $"http://127.0.0.1:{port}";
        var key = new string('r', 32);
        using var factory = new RoomControlApiFactory();
        factory.UseRemoteRealtime(endpoint, key);
        using var admin = factory.CreateClient();

        var backend = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var hostDll = Path.Combine(backend, "RoomControl.Realtime.Host", "bin", configuration, "net10.0",
            "RoomControl.Realtime.Host.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(hostDll);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ROOMCONTROL_SKIP_DOTENV"] = "1";
        start.Environment["RealtimeHost__ListenUrl"] = endpoint;
        start.Environment["RealtimeHost__SharedKey"] = key;
        start.Environment["ConnectionStrings__RoomControl"] = $"Data Source={factory.DatabasePath}";
        start.Environment["DataProtection__KeysPath"] = factory.KeysDirectory;
        using var host = Process.Start(start) ?? throw new InvalidOperationException("Failed to start realtime host.");
        var output = host.StandardOutput.ReadToEndAsync();
        var errors = host.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var health = new HttpClient();
            while (true)
            {
                if (host.HasExited)
                    throw new InvalidOperationException($"Realtime host exited: {await errors} {await output}");
                try
                {
                    using var response = await health.GetAsync($"{endpoint}/health/live", timeout.Token);
                    if (response.IsSuccessStatusCode)
                        break;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(100, timeout.Token);
                }
            }

            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync(RealtimeProtocol.Path)).StatusCode);
            using var adminLogin = await admin.PostAsJsonAsync("/api/auth/login",
                new { username = "admin", password = RoomControlApiFactory.AdminPassword });
            Assert.Equal(HttpStatusCode.NoContent, adminLogin.StatusCode);
            var adminCookie = adminLogin.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            using (var crossOrigin = new HttpRequestMessage(HttpMethod.Get, RealtimeProtocol.Path))
            {
                crossOrigin.Headers.Add("Origin", "http://other.example");
                Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(crossOrigin)).StatusCode);
            }
            using (var directCrossOrigin = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}{RealtimeProtocol.Path}"))
            {
                directCrossOrigin.Headers.Add("Origin", "http://other.example");
                Assert.Equal(HttpStatusCode.Forbidden, (await health.SendAsync(directCrossOrigin)).StatusCode);
            }
            var username = $"viewer-{Guid.NewGuid():N}";
            using var created = await admin.PostAsJsonAsync("/api/users",
                new { username, password = "viewer-pass", role = "viewer", isActive = true });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var user = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var userId = user.RootElement.GetProperty("id").GetGuid();

            using var viewer = factory.CreateClient();
            using var login = await viewer.PostAsJsonAsync("/api/auth/login", new { username, password = "viewer-pass" });
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
            var cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            var room = new Room { Name = $"realtime-{Guid.NewGuid():N}" };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();

            var client = factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
            {
                request.Headers.Cookie = cookie;
                request.Headers.Origin = "http://localhost";
            };
            using var socket = await client.ConnectAsync(new Uri($"ws://localhost{RealtimeProtocol.Path}"), timeout.Token);
            await SendAsync(socket, $"{{\"type\":\"subscribe.room\",\"requestId\":\"1\",\"roomId\":\"{room.Id}\"}}", timeout.Token);
            using (var ack = await ReceiveAsync(socket, timeout.Token))
                Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());

            await factory.Services.GetRequiredService<IRealtimeNotifier>().PublishToRoomAsync(
                room.Id, RealtimeEvents.JoinStateChanged, new { joinNumber = 7 }, timeout.Token);
            using (var message = await ReceiveAsync(socket, timeout.Token))
            {
                Assert.Equal("joinStateChanged", message.RootElement.GetProperty("event").GetString());
                Assert.Equal(7, message.RootElement.GetProperty("payload").GetProperty("joinNumber").GetInt32());
            }

            using (var closing = await client.ConnectAsync(new Uri($"ws://localhost{RealtimeProtocol.Path}"), timeout.Token))
            {
                await closing.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
                Assert.Equal(WebSocketState.Closed, closing.State);
            }
            using (var oversized = await client.ConnectAsync(new Uri($"ws://localhost{RealtimeProtocol.Path}"), timeout.Token))
            {
                await oversized.SendAsync(
                    new byte[RealtimeProtocol.MaxMessageBytes + 1], WebSocketMessageType.Text, true, timeout.Token);
                var oversizedClose = await oversized.ReceiveAsync(new ArraySegment<byte>(new byte[128]), timeout.Token);
                Assert.Equal(WebSocketMessageType.Close, oversizedClose.MessageType);
                Assert.Equal(WebSocketCloseStatus.MessageTooBig, oversizedClose.CloseStatus);
            }

            using var updated = await admin.PutAsJsonAsync($"/api/users/{userId}", new { isActive = false });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal(0, factory.Services.GetRequiredService<RealtimeConnectionRegistry>().Count);
            var receive = socket.ReceiveAsync(new ArraySegment<byte>(new byte[128]), timeout.Token);
            WebSocketReceiveResult? close = null;
            var exception = await Record.ExceptionAsync(async () => close = await receive.WaitAsync(TimeSpan.FromSeconds(5)));
            if (exception is null)
                Assert.Equal(WebSocketMessageType.Close, close!.MessageType);
            else
                Assert.True(exception is WebSocketException or IOException, exception.ToString());

            host.Kill();
            await host.WaitForExitAsync();
            var unavailable = factory.Server.CreateWebSocketClient();
            unavailable.ConfigureRequest = request => request.Headers.Cookie = adminCookie;
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                unavailable.ConnectAsync(new Uri($"ws://localhost{RealtimeProtocol.Path}"), timeout.Token));
            Assert.Contains("502", failure.Message);
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill();
                await host.WaitForExitAsync();
            }
        }
    }

    private static Task SendAsync(WebSocket socket, string message, CancellationToken token) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, token);

    private static async Task<JsonDocument> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        using var payload = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            payload.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return JsonDocument.Parse(payload.ToArray());
    }
}
