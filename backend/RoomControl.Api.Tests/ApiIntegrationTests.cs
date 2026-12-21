using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>集成测试会改写进程级环境变量，因此与其它测试集合串行执行。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ApiIntegrationCollection
{
    public const string Name = "api-integration";
}

/// <summary>用临时 SQLite 文件启动真实 API，覆盖认证、授权、限流与凭据保护链路。</summary>
public sealed class RoomControlApiFactory : WebApplicationFactory<Program>
{
    public const string AdminPassword = "Admin-pass-2026";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "roomcontrol-api-tests",
        Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _previousEnvironment = [];

    public RoomControlApiFactory()
    {
        Directory.CreateDirectory(_root);
        SetEnvironment("ConnectionStrings__RoomControl", $"Data Source={Path.Combine(_root, "roomcontrol.db")}");
        SetEnvironment("Authentication__AdminUser", "admin");
        SetEnvironment("Authentication__AdminPassword", AdminPassword);
        SetEnvironment("DataProtection__KeysPath", Path.Combine(_root, "keys"));
        SetEnvironment("Security__AllowedOrigins__0", "http://allowed.example");
        SetEnvironment("Diagnostics__LogDirectory", Path.Combine(_root, "logs"));
        SetEnvironment("Camera__MediaMtxWebRtcUrl", "http://mediamtx.test:8889");
        SetEnvironment("Camera__RecordingRoot", Path.Combine(_root, "recordings"));
        SetEnvironment("Camera__MediaMtx__Enabled", "false");
        // 集成测试共用一个客户端 IP；放宽登录限流，避免用例数量增长后互相误伤。
        SetEnvironment("RateLimiting__LoginPermitLimit", "500");
        // 避免开发者本地的 .env 影响测试配置。
        SetEnvironment("ROOMCONTROL_SKIP_DOTENV", "1");
    }

    public string LogDirectory => Path.Combine(_root, "logs");
    public string RecordingDirectory => Path.Combine(_root, "recordings");
    public HttpStatusCode MediaMtxHealthStatus { get; set; } = HttpStatusCode.OK;
    public HttpStatusCode? MediaMtxPathGetStatus { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new MediaMtxAuthLoopbackTestStartupFilter());
            var reconciliation = services.Single(item =>
                item.ServiceType == typeof(IHostedService) &&
                item.ImplementationType == typeof(CameraRecordingReconciliationService));
            services.Remove(reconciliation);
            services.RemoveAll<MediaMtxClient>();
            services.AddSingleton(provider => new MediaMtxClient(
                new HttpClient(new MediaMtxStubHandler(() => MediaMtxHealthStatus, () => MediaMtxPathGetStatus)),
                provider.GetRequiredService<IConfiguration>()));
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            RestoreEnvironment();
        }
    }

    internal sealed class MediaMtxAuthLoopbackTestStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path.Equals("/internal/mediamtx/auth", StringComparison.OrdinalIgnoreCase))
                {
                    context.Connection.RemoteIpAddress =
                        context.Request.Headers.ContainsKey("X-Test-MediaMtx-Loopback")
                            ? System.Net.IPAddress.Loopback
                            : System.Net.IPAddress.Parse("203.0.113.50");
                }

                await nextMiddleware();
            });
            next(app);
        };
    }

    // xUnit 可能优先调用 DisposeAsync；同样不释放宿主：Quartz 的日志提供程序是进程级静态状态，
    // 宿主释放后其它测试集合的调度器会引用已释放的 LoggerFactory。
    public override ValueTask DisposeAsync()
    {
        RestoreEnvironment();
        return ValueTask.CompletedTask;
    }

    private void RestoreEnvironment()
    {
        foreach (var (name, value) in _previousEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private void SetEnvironment(string name, string value)
    {
        _previousEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class MediaMtxStubHandler(
        Func<HttpStatusCode> healthStatus,
        Func<HttpStatusCode?> pathGetStatus) : HttpMessageHandler
    {
        private readonly Dictionary<string, (bool Record, string RecordPath)> _paths = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/v3/info")
            {
                return new HttpResponseMessage(healthStatus())
                {
                    Content = JsonContent.Create(new { version = "v1.22.1" })
                };
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v3/paths/list")
                return new HttpResponseMessage(healthStatus());
            if (!path.StartsWith("/v3/config/paths/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var name = path[(path.LastIndexOf('/') + 1)..];
            var body = request.Content is null
                ? null
                : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            using (body)
            lock (_paths)
            {
                if (request.Method == HttpMethod.Get)
                {
                    if (pathGetStatus() is { } forcedStatus)
                        return new HttpResponseMessage(forcedStatus);
                    return _paths.TryGetValue(name, out var current)
                        ? new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = JsonContent.Create(new { record = current.Record, recordPath = current.RecordPath })
                        }
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (request.Method == HttpMethod.Delete)
                    return new HttpResponseMessage(_paths.Remove(name) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                if (request.Method == HttpMethod.Patch && !_paths.ContainsKey(name))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                var existing = _paths.GetValueOrDefault(name);
                var record = body!.RootElement.TryGetProperty("record", out var recordValue)
                    ? recordValue.GetBoolean() : existing.Record;
                var recordPath = body.RootElement.TryGetProperty("recordPath", out var pathValue)
                    ? pathValue.GetString()! : existing.RecordPath ?? "";
                _paths[name] = (record, recordPath);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }
    }
}

/// <summary>验证真实请求管线上的认证、权限、CSRF 纵深与摄像头凭据保护。</summary>
[Collection(ApiIntegrationCollection.Name)]
public sealed class ApiIntegrationTests(RoomControlApiFactory factory) : IClassFixture<RoomControlApiFactory>
{
    [Fact]
    public async Task MediaMtxHealth_IsAnonymousAndNotCached()
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/mediamtx");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", body.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task MediaMtxHealth_WhenControlApiFails_ReturnsUnavailable()
    {
        factory.MediaMtxHealthStatus = HttpStatusCode.ServiceUnavailable;
        try
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/health/mediamtx");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        finally
        {
            factory.MediaMtxHealthStatus = HttpStatusCode.OK;
        }
    }

    [Fact]
    public async Task MediaMtxVersion_RequiresLoginAndReturnsCurrentVersion()
    {
        using var anonymous = factory.CreateClient();
        using var denied = await anonymous.GetAsync("/api/mediamtx/version");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var client = await LoginAsync();
        using var response = await client.GetAsync("/api/mediamtx/version");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("v1.22.1", body.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task MediaMtxVersion_WhenControlApiFails_ReturnsUnavailable()
    {
        factory.MediaMtxHealthStatus = HttpStatusCode.ServiceUnavailable;
        try
        {
            using var client = await LoginAsync();
            using var response = await client.GetAsync("/api/mediamtx/version");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            factory.MediaMtxHealthStatus = HttpStatusCode.OK;
        }
    }

    [Fact]
    public async Task AnonymousApiRequest_ReturnsUnauthorized()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/rooms");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Login_WithWrongPassword_ReturnsUnauthorized()
    {
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = "wrong-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LoginOverHttps_IssuesSecureCookie()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(
            response.Headers.GetValues("Set-Cookie"),
            cookie => cookie.Contains("Secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UiPreferences_AreSavedForTheCurrentUserOnly()
    {
        using var admin = await LoginAsync();
        using (var initial = JsonDocument.Parse(await admin.GetStringAsync("/api/auth/ui-preferences")))
        {
            Assert.Equal(JsonValueKind.Null, initial.RootElement.GetProperty("preferences").ValueKind);
        }

        var saved = await admin.PutAsJsonAsync(
            "/api/auth/ui-preferences",
            new { preferences = new { theme = "ocean", railCollapsed = true } });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using (var loaded = JsonDocument.Parse(await admin.GetStringAsync("/api/auth/ui-preferences")))
        {
            var preferences = loaded.RootElement.GetProperty("preferences");
            Assert.Equal("ocean", preferences.GetProperty("theme").GetString());
            Assert.True(preferences.GetProperty("railCollapsed").GetBoolean());
        }
        Assert.DoesNotContain(
            "/api/auth/ui-preferences",
            await admin.GetStringAsync("/api/logs?limit=100"),
            StringComparison.OrdinalIgnoreCase);

        var username = $"preferences-viewer-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync(
                "/api/users",
                new { username, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        using var viewer = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await viewer.PostAsJsonAsync(
                "/api/auth/login",
                new { username, password = "viewer-pass" })).StatusCode);
        using var viewerPreferences = JsonDocument.Parse(
            await viewer.GetStringAsync("/api/auth/ui-preferences"));
        Assert.Equal(
            JsonValueKind.Null,
            viewerPreferences.RootElement.GetProperty("preferences").ValueKind);
    }

    [Fact]
    public async Task UiPreferences_RejectsNonObjectPayload()
    {
        using var client = await LoginAsync();

        var response = await client.PutAsJsonAsync(
            "/api/auth/ui-preferences",
            new { preferences = new[] { "invalid" } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Responses_ContainSecurityHeaders()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("same-origin", response.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.Equal("same-origin", response.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("frame-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        // connect-src 只放行同源与当前主机，不再允许任意 ws/wss 主机。
        Assert.Contains("connect-src 'self' ws://", csp);
        Assert.DoesNotContain("ws: ", csp);
    }

    [Fact]
    public async Task CrossSiteOrigin_IsRejected()
    {
        using var client = await LoginAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/buildings")
        {
            Content = JsonContent.Create(new { name = $"跨站楼栋-{Guid.NewGuid():N}", floorCount = 0 })
        };
        request.Headers.Add("Origin", "http://evil.example");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("ws", "http://localhost", HttpStatusCode.Unauthorized)]
    [InlineData("wss", "https://localhost", HttpStatusCode.Unauthorized)]
    [InlineData("ws", "http://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("wss", "https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("ws", "https://localhost", HttpStatusCode.Forbidden)]
    [InlineData("wss", "http://localhost", HttpStatusCode.Forbidden)]
    public async Task ForwardedWebSocketOrigin_IsValidatedAgainstHttpOrigin(
        string forwardedProto, string origin, HttpStatusCode expected)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/hubs/control");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task ForwardedWebSocket_CanConnectAndJoinRoom()
    {
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

        var webSocketClient = factory.Server.CreateWebSocketClient();
        webSocketClient.ConfigureRequest = request =>
        {
            request.Headers.Cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            request.Headers.Origin = "http://localhost";
            request.Headers["X-Forwarded-Proto"] = "ws";
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await webSocketClient.ConnectAsync(
            new Uri("ws://localhost/hubs/control"), timeout.Token);

        await socket.SendAsync(
            Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"),
            WebSocketMessageType.Text, true, timeout.Token);
        var buffer = new byte[4096];
        var handshake = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal("{}\u001e", Encoding.UTF8.GetString(buffer, 0, handshake.Count));

        var roomId = Guid.NewGuid();
        await socket.SendAsync(
            Encoding.UTF8.GetBytes($"{{\"type\":1,\"invocationId\":\"1\",\"target\":\"JoinRoom\",\"arguments\":[\"{roomId}\"]}}\u001e"),
            WebSocketMessageType.Text, true, timeout.Token);
        var completion = await socket.ReceiveAsync(buffer, timeout.Token);
        using var message = JsonDocument.Parse(
            Encoding.UTF8.GetString(buffer, 0, completion.Count).TrimEnd('\u001e'));
        Assert.Equal(3, message.RootElement.GetProperty("type").GetInt32());
        Assert.Equal("1", message.RootElement.GetProperty("invocationId").GetString());
        Assert.False(message.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task ConfiguredAllowedOrigin_IsAccepted()
    {
        using var client = await LoginAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/buildings")
        {
            Content = JsonContent.Create(new { name = $"代理楼栋-{Guid.NewGuid():N}", floorCount = 0 })
        };
        request.Headers.Add("Origin", "http://allowed.example");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Viewer_CannotCreateBuilding()
    {
        using var admin = await LoginAsync();
        var username = $"viewer-{Guid.NewGuid():N}";
        var created = await admin.PostAsJsonAsync(
            "/api/users",
            new { username, password = "viewer-pass", role = "viewer", isActive = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var viewer = factory.CreateClient();
        var login = await viewer.PostAsJsonAsync(
            "/api/auth/login",
            new { username, password = "viewer-pass" });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

        var response = await viewer.PostAsJsonAsync(
            "/api/buildings",
            new { name = $"观看员楼栋-{Guid.NewGuid():N}", floorCount = 0 });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var groupId = Guid.NewGuid();
        var missingTask = await admin.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.NotFound, missingTask.StatusCode);
        var forbidden = await viewer.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private async Task AssertAdminCanRunPausedScheduleOnceAsync(HttpClient client)
    {
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        Guid mappingId;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            var room = new Room { Name = $"一次执行-{Guid.NewGuid():N}" };
            var controller = new RoomControl.Api.Models.Controller
            {
                Room = room,
                Name = "disabled-test-controller",
                Host = "127.0.0.1",
                Enabled = false
            };
            room.Controller = controller;
            controller.JoinMappings.Add(new JoinMapping
            {
                Controller = controller,
                Name = "上课",
                Kind = JoinKind.Digital,
                SendJoinNumber = 1,
                StateJoinNumber = 2
            });
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            mappingId = controller.JoinMappings.Single().Id;
        }

        var scheduleService = factory.Services.GetRequiredService<ScheduleService>();
        var created = await scheduleService.CreateGroupAsync(
            [mappingId],
            $"立即执行-{Guid.NewGuid():N}",
            ScheduleKind.Weekly,
            null,
            1,
            TimeSpan.Zero,
            CancellationToken.None);
        var groupId = created[0].GroupId!.Value;
        var scheduleId = created[0].Id;
        var nextRunAtUtc = created[0].NextRunAtUtc;

        async Task<ScheduleExecution[]> WaitForExecutionsAsync(int count)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            ScheduleExecution[] found = [];
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var db = await contextFactory.CreateDbContextAsync();
                found = await db.ScheduleExecutions.AsNoTracking()
                    .Where(item => item.ScheduleId == scheduleId)
                    .ToArrayAsync();
                if (found.Length >= count && found.All(item => item.CompletedAtUtc is not null))
                {
                    return found;
                }

                await Task.Delay(50);
            }

            return found;
        }

        var response = await client.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using (var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(groupId, payload.RootElement.GetProperty("groupId").GetGuid());
            Assert.Equal(1, payload.RootElement.GetProperty("targetCount").GetInt32());
        }

        var executions = await WaitForExecutionsAsync(1);
        var execution = Assert.Single(executions);
        Assert.Equal("Failed", execution.Status);

        await using (var activeDb = await contextFactory.CreateDbContextAsync())
        {
            var activeSchedule = await activeDb.Schedules.SingleAsync(item => item.Id == scheduleId);
            Assert.True(activeSchedule.Enabled);
            Assert.Equal(nextRunAtUtc, activeSchedule.NextRunAtUtc);
        }

        await scheduleService.SetGroupEnabledAsync(groupId, false, CancellationToken.None);
        var pausedResponse = await client.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.Accepted, pausedResponse.StatusCode);
        var pausedExecutions = await WaitForExecutionsAsync(2);
        Assert.Equal(2, pausedExecutions.Length);
        Assert.All(pausedExecutions, item => Assert.Equal("Failed", item.Status));

        await using var verifyDb = await contextFactory.CreateDbContextAsync();
        var schedule = await verifyDb.Schedules.SingleAsync(item => item.Id == scheduleId);
        Assert.False(schedule.Enabled);
        Assert.Null(schedule.NextRunAtUtc);
    }

    [Fact]
    public async Task Admin_CanCreateBuildingAndRoom_AndAuditLogRecordsIt()
    {
        using var client = await LoginAsync();
        var building = $"测试楼-{Guid.NewGuid():N}";
        var created = await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var floor = await ReadSingleFloorAsync(client, building);
        var room = $"教室-{Guid.NewGuid():N}";
        var roomResponse = await client.PostAsJsonAsync(
            "/api/rooms",
            new { name = room, building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);

        var logs = await client.GetStringAsync("/api/logs?limit=100");
        using var document = JsonDocument.Parse(logs);
        Assert.Contains(
            document.RootElement.GetProperty("items").EnumerateArray(),
            entry => entry.GetProperty("statusCode").GetInt32() == (int)HttpStatusCode.Created &&
                entry.GetProperty("actor").GetString() == "admin");

        await AssertAdminCanRunPausedScheduleOnceAsync(client);
    }

    [Fact]
    public async Task Logs_ArePagedFilteredAndCountedOnServer()
    {
        using var client = await LoginAsync();
        var marker = $"分页楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = marker, floorCount = 0 })).StatusCode);
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = $"{marker}-2", floorCount = 0 })).StatusCode);

        var first = JsonDocument.Parse(await client.GetStringAsync("/api/logs?limit=1&offset=0"));
        var second = JsonDocument.Parse(await client.GetStringAsync("/api/logs?limit=1&offset=1"));
        Assert.Equal(1, first.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(1, second.RootElement.GetProperty("items").GetArrayLength());
        Assert.True(first.RootElement.GetProperty("total").GetInt32() >= 2);
        Assert.NotEqual(
            first.RootElement.GetProperty("items")[0].GetProperty("id").GetString(),
            second.RootElement.GetProperty("items")[0].GetProperty("id").GetString());

        using var filtered = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/logs?limit=50&q={Uri.EscapeDataString(marker)}"));
        Assert.All(
            filtered.RootElement.GetProperty("items").EnumerateArray(),
            item => Assert.Contains(marker, item.GetProperty("target").GetString()));

        using var counts = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/logs/counts?q={Uri.EscapeDataString(marker)}"));
        Assert.True(counts.RootElement.GetProperty("total").GetInt32() >= 1);
        Assert.Contains(
            counts.RootElement.GetProperty("categories").EnumerateArray(),
            item => item.GetProperty("category").GetString() == "configuration" &&
                item.GetProperty("count").GetInt32() >= 1);

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(1).ToString("O"));
        using var days = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/logs/days?from={from}&to={to}&utcOffsetMinutes=0"));
        Assert.True(days.RootElement.GetArrayLength() >= 1);
    }

    [Fact]
    public async Task RoomStateSnapshot_ReturnsEpochVersionAndJoinedController()
    {
        using var client = await LoginAsync();
        var building = $"状态楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        var floor = await ReadSingleFloorAsync(client, building);
        var roomName = $"状态教室-{Guid.NewGuid():N}";
        using var createdRoom = JsonDocument.Parse(
            await (await client.PostAsJsonAsync("/api/rooms", new { name = roomName, building, floor }))
                .Content.ReadAsStringAsync());
        var roomId = createdRoom.RootElement.GetProperty("id").GetGuid();

        using var createdController = JsonDocument.Parse(
            await (await client.PostAsJsonAsync(
                $"/api/rooms/{roomId}/controller",
                new { adapterType = "crestron-cip", host = "127.0.0.1", port = 41794, ipid = 3 }))
                .Content.ReadAsStringAsync());
        var controllerId = createdController.RootElement.GetProperty("id").GetGuid();

        using var snapshot = JsonDocument.Parse(
            await client.GetStringAsync($"/api/rooms/{roomId}/state"));
        Assert.Equal(roomId, snapshot.RootElement.GetProperty("roomId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(snapshot.RootElement.GetProperty("epoch").GetString()));
        Assert.True(snapshot.RootElement.GetProperty("version").GetInt64() >= 0);
        Assert.Equal(controllerId, snapshot.RootElement.GetProperty("controller").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task PasswordPolicy_RequiresLongerAdminAndAcceptsEightCharacterOperator()
    {
        using var client = await LoginAsync();
        var username = $"ops-{Guid.NewGuid():N}";

        var tooShort = await client.PostAsJsonAsync(
            "/api/users",
            new { username, password = "short12", role = "operator", isActive = true });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);

        var accepted = await client.PostAsJsonAsync(
            "/api/users",
            new { username, password = "eight-ch", role = "operator", isActive = true });
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
    }

    [Fact]
    public async Task CameraPassword_IsEncryptedAtRestAndRedactedFromDefaultExport()
    {
        using var client = await LoginAsync();
        var building = $"摄像头楼-{Guid.NewGuid():N}";
        await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 });
        var floor = await ReadSingleFloorAsync(client, building);
        var roomName = $"摄像头教室-{Guid.NewGuid():N}";
        var roomResponse = await client.PostAsJsonAsync(
            "/api/rooms",
            new { name = roomName, building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);
        using var roomDocument = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        var roomId = roomDocument.RootElement.GetProperty("id").GetGuid();

        var noCameraCapability = await client.GetAsync(
            $"/api/rooms/{roomId}/camera/ptz-capability");
        Assert.Equal(HttpStatusCode.NotFound, noCameraCapability.StatusCode);

        foreach (var presetId in new[] { 5, 6 })
        {
            var savePreset = await client.PutAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}", null);
            var recallPreset = await client.PostAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall", null);
            Assert.Equal(HttpStatusCode.NotFound, savePreset.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, recallPreset.StatusCode);
        }

        var saveCamera = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera",
            new
            {
                rtspUrl = "rtsp://192.168.1.64:554/Streaming/Channels/102",
                username = "camera-admin",
                password = "Camera#2024"
            });
        Assert.Equal(HttpStatusCode.NoContent, saveCamera.StatusCode);

        var invalidPtzDirection = await client.PostAsJsonAsync(
            $"/api/rooms/{roomId}/camera/ptz",
            new { direction = 99, moving = true });
        Assert.Equal(HttpStatusCode.BadRequest, invalidPtzDirection.StatusCode);
        foreach (var presetId in new[] { 0, 7 })
        {
            var invalidSave = await client.PutAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}", null);
            var invalidRecall = await client.PostAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall", null);
            Assert.Equal(HttpStatusCode.BadRequest, invalidSave.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, invalidRecall.StatusCode);
        }

        using (var rooms = JsonDocument.Parse(await client.GetStringAsync("/api/rooms")))
        {
            var camera = rooms.RootElement.EnumerateArray()
                .Single(room => room.GetProperty("id").GetGuid() == roomId)
                .GetProperty("camera");
            Assert.Equal(
                "rtsp://192.168.1.64:554/Streaming/Channels/102",
                camera.GetProperty("cameraRtspUrl").GetString());
            Assert.Equal(
                $"/api/rooms/{roomId}/camera/webrtc",
                camera.GetProperty("cameraWebRtcUrl").GetString());
            Assert.False(camera.TryGetProperty("password", out _));
        }

        string playbackToken;
        using (var noRedirectClient = factory.CreateClient(
                   new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        {
            var login = await noRedirectClient.PostAsJsonAsync(
                "/api/auth/login",
                new { username = "admin", password = RoomControlApiFactory.AdminPassword });
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

            var playback = await noRedirectClient.GetAsync($"/api/rooms/{roomId}/camera/webrtc");
            Assert.Equal(HttpStatusCode.Redirect, playback.StatusCode);
            Assert.StartsWith(
                $"http://mediamtx.test:8889/room-{roomId:N}?roomControlToken=",
                playback.Headers.Location?.ToString());
            var playbackQuery = QueryHelpers.ParseQuery(playback.Headers.Location!.Query);
            playbackToken = Assert.IsType<string>(Assert.Single(playbackQuery["roomControlToken"]));
            Assert.DoesNotContain("controls", playbackQuery.Keys);
            using var playbackWithoutControls = await noRedirectClient.GetAsync(
                $"/api/rooms/{roomId}/camera/webrtc?controls=false&t=1");
            Assert.Equal(HttpStatusCode.Redirect, playbackWithoutControls.StatusCode);
            Assert.StartsWith(
                $"http://mediamtx.test:8889/room-{roomId:N}?controls=false&roomControlToken=",
                playbackWithoutControls.Headers.Location?.ToString());
            using var playbackWithControls = await noRedirectClient.GetAsync(
                $"/api/rooms/{roomId}/camera/webrtc?controls=true");
            Assert.StartsWith(
                $"http://mediamtx.test:8889/room-{roomId:N}?controls=true&roomControlToken=",
                playbackWithControls.Headers.Location?.ToString());
            Assert.Equal("SAMEORIGIN", playback.Headers.GetValues("X-Frame-Options").Single());
            Assert.Contains(
                "frame-ancestors 'self'",
                playback.Headers.GetValues("Content-Security-Policy").Single());
        }

        var viewerName = $"camera-viewer-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(
            "/api/users",
            new { username = viewerName, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        using var viewerClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await viewerClient.PostAsJsonAsync(
            "/api/auth/login",
            new { username = viewerName, password = "viewer-pass" })).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewerClient.GetAsync($"/api/rooms/{roomId}/camera/webrtc")).StatusCode);

        var operatorName = $"camera-operator-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(
            "/api/users",
            new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        using var operatorClient = factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.NoContent, (await operatorClient.PostAsJsonAsync(
            "/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);
        using var playbackPage = await operatorClient.GetAsync($"/api/rooms/{roomId}/camera/webrtc");
        Assert.Equal(HttpStatusCode.Redirect, playbackPage.StatusCode);

        using var mediaMtxAuthClient = factory.CreateClient();
        using var remoteMediaMtxAuthClient = factory.CreateClient();
        remoteMediaMtxAuthClient.BaseAddress = new Uri("https://localhost");
        var mediaMtxAuthPath = "/internal/mediamtx/auth";
        var mediaMtxAuthBody = new
        {
            action = "read",
            path = $"room-{roomId:N}",
            protocol = "webrtc"
        };
        using var tokenMediaMtxAuth = await remoteMediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                mediaMtxAuthBody.action,
                mediaMtxAuthBody.path,
                mediaMtxAuthBody.protocol,
                query = $"roomControlToken={Uri.EscapeDataString(playbackToken)}"
            });
        Assert.Equal(HttpStatusCode.OK, tokenMediaMtxAuth.StatusCode);
        using var tokenWrongRoomAuth = await remoteMediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                mediaMtxAuthBody.action,
                path = $"room-{Guid.NewGuid():N}",
                mediaMtxAuthBody.protocol,
                query = $"roomControlToken={Uri.EscapeDataString(playbackToken)}"
            });
        Assert.Equal(HttpStatusCode.Unauthorized, tokenWrongRoomAuth.StatusCode);
        using var insecureRemoteMediaMtxAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                user = operatorName,
                password = "operator-pass",
                mediaMtxAuthBody.action,
                mediaMtxAuthBody.path,
                mediaMtxAuthBody.protocol
            });
        Assert.Equal(HttpStatusCode.Unauthorized, insecureRemoteMediaMtxAuth.StatusCode);

        mediaMtxAuthClient.DefaultRequestHeaders.Add("X-Test-MediaMtx-Loopback", "true");
        using var viewerMediaMtxAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                user = viewerName,
                password = "viewer-pass",
                mediaMtxAuthBody.action,
                mediaMtxAuthBody.path,
                mediaMtxAuthBody.protocol
            });
        Assert.Equal(HttpStatusCode.Unauthorized, viewerMediaMtxAuth.StatusCode);
        using var operatorMediaMtxAuth = await remoteMediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                user = operatorName,
                password = "operator-pass",
                mediaMtxAuthBody.action,
                mediaMtxAuthBody.path,
                mediaMtxAuthBody.protocol
            });
        Assert.Equal(HttpStatusCode.OK, operatorMediaMtxAuth.StatusCode);
        using var invalidPathMediaMtxAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                user = operatorName,
                password = "operator-pass",
                action = "read",
                path = $"room-{Guid.NewGuid():N}",
                protocol = "webrtc"
            });
        Assert.Equal(HttpStatusCode.Unauthorized, invalidPathMediaMtxAuth.StatusCode);

        var defaultExport = await client.GetStringAsync("/api/config/export");
        Assert.Null(ReadCameraPassword(defaultExport, roomName));

        var secretExport = await client.GetStringAsync("/api/config/export?includeSecrets=true");
        Assert.Equal("Camera#2024", ReadCameraPassword(secretExport, roomName));

        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        await using var db = await contextFactory.CreateDbContextAsync();
        var stored = await db.Rooms.AsNoTracking()
            .Where(item => item.Id == roomId)
            .Select(item => item.CameraPassword)
            .SingleAsync();
        Assert.StartsWith("dp:v1:", stored);
        Assert.DoesNotContain("Camera#2024", stored);
    }

    [Fact]
    public async Task CameraConfig_PreservesDahuaStreamParameters()
    {
        using var client = await LoginAsync();
        var building = $"摄像头楼-{Guid.NewGuid():N}";
        await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 });
        var floor = await ReadSingleFloorAsync(client, building);
        var roomResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "大华教室", building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);
        using var roomDocument = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        var roomId = roomDocument.RootElement.GetProperty("id").GetGuid();
        const string url = "rtsp://192.168.1.64:554/cam/realmonitor?channel=2&subtype=1";

        var response = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera",
            new { rtspUrl = url, username = "camera-admin", password = "Camera#2024" });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using var rooms = JsonDocument.Parse(await client.GetStringAsync("/api/rooms"));
        var camera = rooms.RootElement.EnumerateArray()
            .Single(room => room.GetProperty("id").GetGuid() == roomId)
            .GetProperty("camera");
        Assert.Equal(url, camera.GetProperty("cameraRtspUrl").GetString());
    }

    [Fact]
    public async Task OpenApiDocument_RequiresAdminAndListsEndpoints()
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/openapi/v1.json")).StatusCode);

        using var admin = await LoginAsync();
        var response = await admin.GetAsync("/api/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/api/rooms", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HealthEndpoints_ReportLivenessAndDatabaseReadiness()
    {
        using var client = factory.CreateClient();

        var live = await client.GetAsync("/health/live");
        var ready = await client.GetAsync("/health/ready");
        var legacy = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Contains("\"disk\":\"ok\"", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RequestId_IsGeneratedOrEchoed()
    {
        using var client = factory.CreateClient();

        var generated = await client.GetAsync("/health/live");
        Assert.True(generated.Headers.TryGetValues("X-Request-Id", out var generatedValues));
        Assert.False(string.IsNullOrWhiteSpace(generatedValues!.Single()));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("X-Request-Id", "client-request-1");
        var echoed = await client.SendAsync(request);
        Assert.Equal("client-request-1", echoed.Headers.GetValues("X-Request-Id").Single());
    }

    [Fact]
    public async Task AuditLogs_RequireOperatorRole()
    {
        using var admin = await LoginAsync();

        var viewerName = $"log-viewer-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync(
                "/api/users",
                new { username = viewerName, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        var operatorName = $"log-operator-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync(
                "/api/users",
                new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);

        using var viewer = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await viewer.PostAsJsonAsync("/api/auth/login", new { username = viewerName, password = "viewer-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/logs/days?from=2026-01-01&to=2026-12-31")).StatusCode);

        using var operatorClient = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await operatorClient.PostAsJsonAsync("/api/auth/login", new { username = operatorName, password = "operator-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/logs?limit=10")).StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_RequireOperatorOrAdmin()
    {
        using var admin = await LoginAsync();
        var viewerName = $"record-viewer-{Guid.NewGuid():N}";
        var operatorName = $"record-operator-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
            new { username = viewerName, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
            new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        using var viewer = factory.CreateClient();
        using var operatorClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsJsonAsync("/api/auth/login",
            new { username = viewerName, password = "viewer-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await operatorClient.PostAsJsonAsync("/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);

        var roomId = Guid.NewGuid();
        var recordingId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();
        var url = $"/api/rooms/{roomId}/camera/recordings";
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/camera/recordings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await operatorClient.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/camera/recording-rooms")).StatusCode);
        var activeRoom = new Room { Name = $"录像中-{Guid.NewGuid():N}" };
        var finishedRoom = new Room { Name = $"录像结束-{Guid.NewGuid():N}" };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            db.Rooms.AddRange(activeRoom, finishedRoom);
            db.CameraRecordings.AddRange(
                new CameraRecording
                {
                    RoomId = activeRoom.Id, Actor = "admin", DirectoryName = $"test-{activeRoom.Id:N}",
                    Status = CameraRecordingStatus.Recording, StartedAtUtc = DateTimeOffset.UtcNow
                },
                new CameraRecording
                {
                    RoomId = finishedRoom.Id, Actor = "admin", DirectoryName = $"test-{finishedRoom.Id:N}",
                    Status = CameraRecordingStatus.Completed, StartedAtUtc = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
        }
        var activeRooms = await viewer.GetFromJsonAsync<Guid[]>("/api/camera/recording-rooms");
        Assert.NotNull(activeRooms);
        Assert.Contains(activeRoom.Id, activeRooms);
        Assert.DoesNotContain(finishedRoom.Id, activeRooms);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/camera/recordings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"{url}/{recordingId}/{segmentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/camera/recordings")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.DeleteAsync($"{url}/{recordingId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.DeleteAsync($"{url}/{recordingId}/{segmentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"{url}/{recordingId}/{segmentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync($"{url}/{recordingId}/{segmentId}")).StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_LegacyCookieGetsUserIdAndMismatchedIdIsRejected()
    {
        using var admin = await LoginAsync();
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        var user = await db.Users.AsNoTracking().SingleAsync(item => item.Username == "admin");
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        string Ticket(Guid? userId)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, user.Username),
                new(ClaimTypes.Role, "admin"),
                new(UserService.SecurityStampClaimType, user.SecurityStamp)
            };
            if (userId.HasValue)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            return options.TicketDataFormat.Protect(new AuthenticationTicket(
                new ClaimsPrincipal(identity),
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10) },
                CookieAuthenticationDefaults.AuthenticationScheme));
        }

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var oldCookie = new HttpRequestMessage(HttpMethod.Get, $"/api/camera/recordings?roomId={Guid.NewGuid()}");
        oldCookie.Headers.Add("Cookie", $"{options.Cookie.Name}={Ticket(null)}");
        using var oldResponse = await client.SendAsync(oldCookie);
        Assert.Equal(HttpStatusCode.OK, oldResponse.StatusCode);

        using var wrongCookie = new HttpRequestMessage(HttpMethod.Get, "/api/camera/recordings/trash");
        wrongCookie.Headers.Add("Cookie", $"{options.Cookie.Name}={Ticket(Guid.NewGuid())}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrongCookie)).StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_OperatorsCanDeleteOwnAndRestoreOnlyWhatTheyDeleted()
    {
        using var admin = await LoginAsync();
        var operatorName = $"rec-op-{Guid.NewGuid():N}";
        var otherName = $"rec-other-{Guid.NewGuid():N}";
        foreach (var name in new[] { operatorName, otherName })
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
                new { username = name, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        using var op = factory.CreateClient();
        using var other = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await op.PostAsJsonAsync("/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await other.PostAsJsonAsync("/api/auth/login",
            new { username = otherName, password = "operator-pass" })).StatusCode);

        var room = new Room { Name = $"权限-{Guid.NewGuid():N}", CameraRtspUrl = "rtsp://camera.test/stream" };
        Guid operatorId, otherId, adminId;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            operatorId = await db.Users.Where(user => user.Username == operatorName).Select(user => user.Id).SingleAsync();
            otherId = await db.Users.Where(user => user.Username == otherName).Select(user => user.Id).SingleAsync();
            adminId = await db.Users.Where(user => user.Username == "admin").Select(user => user.Id).SingleAsync();
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
        }
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync($"{url}/start", null)).StatusCode);
        CameraRecording own;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
            own = await db.CameraRecordings.AsNoTracking().SingleAsync(recording => recording.RoomId == room.Id);
        Assert.Equal(operatorId, own.OwnerUserId);
        await File.WriteAllBytesAsync(Path.Combine(factory.RecordingDirectory, own.DirectoryName, "own.mp4"), [1, 2]);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync($"{url}/stop", null)).StatusCode);

        CameraRecordingSegment ownSegment;
        var records = new[]
        {
            new CameraRecording { RoomId = room.Id, Actor = "admin", OwnerUserId = adminId, DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed },
            new CameraRecording { RoomId = room.Id, Actor = otherName, OwnerUserId = otherId, DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed },
            new CameraRecording { RoomId = room.Id, Actor = operatorName, DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed },
            new CameraRecording { RoomId = room.Id, Actor = operatorName, OwnerUserId = Guid.NewGuid(), DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed }
        };
        var segments = records.Select(record => new CameraRecordingSegment
        {
            RecordingId = record.Id, FileName = "file.mp4", SizeBytes = 1
        }).ToArray();
        foreach (var record in records)
        {
            var directory = Path.Combine(factory.RecordingDirectory, record.DirectoryName);
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, "file.mp4"), [3]);
        }
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            ownSegment = await db.CameraRecordingSegments.AsNoTracking().SingleAsync(segment => segment.RecordingId == own.Id);
            db.CameraRecordings.AddRange(records);
            db.CameraRecordingSegments.AddRange(segments);
            await db.SaveChangesAsync();
        }

        var list = (await op.GetFromJsonAsync<JsonElement[]>($"/api/camera/recordings?roomId={room.Id}"))!;
        bool CanDelete(Guid id) => list.Single(item => item.GetProperty("recording").GetProperty("id").GetGuid() == id)
            .GetProperty("canDelete").GetBoolean();
        Assert.True(CanDelete(own.Id));
        Assert.All(records, record => Assert.False(CanDelete(record.Id)));
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync($"{url}/{records[0].Id}/{segments[0].Id}")).StatusCode);
        for (var i = 0; i < records.Length; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync($"{url}/{records[i].Id}/{segments[i].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync($"{url}/{own.Id}")).StatusCode);

        var adminList = (await admin.GetFromJsonAsync<JsonElement[]>($"/api/camera/recordings?roomId={room.Id}"))!;
        Assert.True(adminList.Single(item => item.GetProperty("recording").GetProperty("id").GetGuid() == records[2].Id)
            .GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{url}/{records[2].Id}/{segments[2].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{url}/{records[1].Id}/{segments[1].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
        var trash = (await op.GetFromJsonAsync<JsonElement[]>("/api/camera/recordings/trash"))!;
        Assert.True(trash.Single(item => item.GetProperty("id").GetGuid() == ownSegment.Id).GetProperty("canRestore").GetBoolean());
        Assert.False(trash.Single(item => item.GetProperty("id").GetGuid() == segments[1].Id).GetProperty("canRestore").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"/api/camera/recordings/trash/{segments[1].Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync($"/api/camera/recordings/trash/{ownSegment.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync($"/api/camera/recordings/trash/{ownSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await op.PostAsync($"/api/camera/recordings/trash/{ownSegment.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"/api/camera/recordings/trash/{ownSegment.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/camera/recordings/trash/{ownSegment.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{url}/{own.Id}?onlyIfEmpty=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await op.PostAsync($"/api/camera/recordings/trash/{ownSegment.Id}/restore", null)).StatusCode);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
            Assert.Equal(operatorId, (await db.CameraRecordings.AsNoTracking().SingleAsync(recording => recording.Id == own.Id)).OwnerUserId);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_ListFiltersByBuildingFloorAndRoom()
    {
        using var client = await LoginAsync();
        var building = $"录像筛选-{Guid.NewGuid():N}";
        var otherBuilding = $"其他楼-{Guid.NewGuid():N}";
        Room[] rooms =
        [
            new() { Name = "101", Building = building, Floor = "一楼" },
            new() { Name = "102", Building = building, Floor = "一楼" },
            new() { Name = "201", Building = building, Floor = "二楼" },
            new() { Name = "101", Building = otherBuilding, Floor = "一楼" }
        ];
        var recordings = rooms.Select((room, index) => new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = $"test-{room.Id:N}",
            Status = CameraRecordingStatus.Completed,
            StartedAtUtc = new DateTimeOffset(2020, 1, index + 1, 0, 0, 0, TimeSpan.Zero)
        }).ToArray();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            db.Rooms.AddRange(rooms);
            db.CameraRecordings.AddRange(recordings);
            db.CameraRecordingSegments.Add(new CameraRecordingSegment
            {
                RecordingId = recordings[0].Id,
                FileName = "片段.mp4",
                SizeBytes = 123
            });
            await db.SaveChangesAsync();
        }

        async Task<JsonElement[]> ReadItems(string query)
        {
            using var response = await client.GetAsync($"/api/camera/recordings{query}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        var ids = rooms.Select(room => room.Id).ToHashSet();
        var all = await ReadItems("");
        var ours = all.Where(item => ids.Contains(item.GetProperty("roomId").GetGuid())).ToArray();
        Assert.Equal(rooms.Reverse().Select(room => room.Id),
            ours.Select(item => item.GetProperty("roomId").GetGuid()));
        var first = ours.Single(item => item.GetProperty("roomId").GetGuid() == rooms[0].Id);
        Assert.Equal(building, first.GetProperty("building").GetString());
        Assert.Equal("一楼", first.GetProperty("floor").GetString());
        Assert.Equal("101", first.GetProperty("roomName").GetString());
        Assert.Equal("片段.mp4", first.GetProperty("recording").GetProperty("segments")[0].GetProperty("fileName").GetString());

        var buildingQuery = $"?building={Uri.EscapeDataString(building)}";
        Assert.Equal(3, (await ReadItems(buildingQuery)).Length);
        var floorQuery = $"{buildingQuery}&floor={Uri.EscapeDataString("一楼")}";
        Assert.Equal(2, (await ReadItems(floorQuery)).Length);
        var roomItems = await ReadItems($"{floorQuery}&roomId={rooms[0].Id}");
        Assert.Equal(rooms[0].Id, Assert.Single(roomItems).GetProperty("roomId").GetGuid());
        Assert.Empty(await ReadItems($"{floorQuery}&roomId={rooms[2].Id}"));

        var start = Uri.EscapeDataString("2020-01-01T08:00:00+08:00");
        var end = Uri.EscapeDataString("2020-01-02T08:00:00+08:00");
        var dateItems = await ReadItems($"{floorQuery}&startUtc={start}&endUtc={end}");
        Assert.Equal(rooms[0].Id, Assert.Single(dateItems).GetProperty("roomId").GetGuid());
        Assert.Empty(await ReadItems($"{floorQuery}&roomId={rooms[1].Id}&startUtc={start}&endUtc={end}"));
        Assert.Equal(2, (await ReadItems($"{buildingQuery}&startUtc={end}")).Length);
        Assert.Single(await ReadItems($"{buildingQuery}&endUtc={end}"));
        using var invalidDate = await client.GetAsync($"/api/camera/recordings{buildingQuery}&startUtc={end}&endUtc={end}");
        Assert.Equal(HttpStatusCode.BadRequest, invalidDate.StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_ConfiguredRootPreservesExistingAndActiveRecordings()
    {
        using var client = await LoginAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/recording-storage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PutAsJsonAsync("/api/recording-storage", new { recordingRoot = "relative" })).StatusCode);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        var configuredRoot = configuration["Camera:RecordingRoot"];
        var recordingStorageRoot = configuration["RecordingStorage:Root"];
        Assert.Equal(factory.RecordingDirectory, configuredRoot);

        var building = $"录像目录-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        var floor = await ReadSingleFloorAsync(client, building);
        using var roomResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "301", building, floor });
        using var roomJson = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        var roomId = roomJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera", new { rtspUrl = "rtsp://192.168.1.64:554/stream" })).StatusCode);
        var recordingUrl = $"/api/rooms/{roomId}/camera/recordings";
        var newRoot = Path.Combine(Path.GetDirectoryName(factory.RecordingDirectory)!, $"recordings-{Guid.NewGuid():N}");
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{recordingUrl}/start", null)).StatusCode);
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                .CreateDbContextAsync();
            var oldRecording = await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == roomId);
            Assert.Equal(factory.RecordingDirectory, oldRecording.StorageRoot);
            var oldDirectory = Path.Combine(oldRecording.StorageRoot!, oldRecording.DirectoryName);
            await File.WriteAllBytesAsync(Path.Combine(oldDirectory, "old.mp4"), [1, 2, 3]);

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{recordingUrl}/stop", null)).StatusCode);
            var oldSegment = await db.CameraRecordingSegments.AsNoTracking()
                .SingleAsync(item => item.RecordingId == oldRecording.Id);
            Assert.Equal(HttpStatusCode.OK,
                (await client.GetAsync($"{recordingUrl}/{oldRecording.Id}/{oldSegment.Id}")).StatusCode);

            await db.CameraRecordings.Where(item => item.Id == oldRecording.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.StorageRoot, (string?)null));
            Assert.Equal(HttpStatusCode.OK,
                (await client.GetAsync($"{recordingUrl}/{oldRecording.Id}/{oldSegment.Id}")).StatusCode);
            await db.CameraRecordings.Where(item => item.Id == oldRecording.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.StorageRoot, oldRecording.StorageRoot));

            configuration["RecordingStorage:Root"] = newRoot;
            await db.CameraRecordings.Where(item => item.Id == oldRecording.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.StorageRoot, (string?)null));
            Assert.Equal(HttpStatusCode.OK,
                (await client.GetAsync($"{recordingUrl}/{oldRecording.Id}/{oldSegment.Id}")).StatusCode);
            await db.CameraRecordings.Where(item => item.Id == oldRecording.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.StorageRoot, oldRecording.StorageRoot));

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{recordingUrl}/start", null)).StatusCode);
            var nextRecording = await db.CameraRecordings.AsNoTracking()
                .SingleAsync(item => item.RoomId == roomId && item.Status == CameraRecordingStatus.Recording);
            Assert.Equal(newRoot, nextRecording.StorageRoot);
            Assert.True(Directory.Exists(Path.Combine(newRoot, nextRecording.DirectoryName)));
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{recordingUrl}/stop", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{recordingUrl}/{oldRecording.Id}")).StatusCode);
            Assert.True(File.Exists(Path.Combine(oldDirectory, "old.mp4")));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{recordingUrl}/{nextRecording.Id}")).StatusCode);
        }
        finally
        {
            configuration["RecordingStorage:Root"] = recordingStorageRoot;
        }
    }

    [Fact]
    public async Task CameraRecordings_StopListsAndDownloadsNewAndLegacyFiles()
    {
        using var client = await LoginAsync();
        var building = $"录像楼-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        var floor = await ReadSingleFloorAsync(client, building);
        using var roomResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "301", building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);
        using var roomJson = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        var roomId = roomJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera", new { rtspUrl = "rtsp://192.168.1.64:554/stream" })).StatusCode);
        var url = $"/api/rooms/{roomId}/camera/recordings";
        async Task<Guid[]> RecordingRooms() =>
            (await client.GetFromJsonAsync<Guid[]>("/api/camera/recording-rooms"))!;
        Assert.DoesNotContain(roomId, await RecordingRooms());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
        Assert.Contains(roomId, await RecordingRooms());

        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        var recording = await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == roomId);
        var directory = Path.Combine(factory.RecordingDirectory, recording.DirectoryName);
        var newFileName = $"{building}_{floor}_301_2026-12-19_21-00-00-000000.mp4";
        var legacyDirectory = Path.Combine(directory, $"room-{roomId:N}");
        Directory.CreateDirectory(legacyDirectory);
        var (recordingBytes, indexOffset, _, _) = RecordingPreviewTests.Recording();
        await File.WriteAllBytesAsync(Path.Combine(legacyDirectory, newFileName), recordingBytes);
        await File.WriteAllBytesAsync(Path.Combine(legacyDirectory, "2026-12-19_20-00-00-000000.mp4.mp4"), [4, 5]);

        using var stopResponse = await client.PostAsync($"{url}/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopResponse.StatusCode);
        Assert.DoesNotContain(roomId, await RecordingRooms());
        using var result = JsonDocument.Parse(await stopResponse.Content.ReadAsStringAsync());
        Assert.False(result.RootElement.GetProperty("isRecording").GetBoolean());
        var segments = result.RootElement.GetProperty("items")[0].GetProperty("segments").EnumerateArray().ToArray();
        Assert.Equal(2, segments.Length);
        var newSegment = segments.Single(segment => segment.GetProperty("fileName").GetString()!.EndsWith(newFileName));
        var oldSegment = segments.Single(segment => segment.GetProperty("fileName").GetString()!.EndsWith(".mp4.mp4"));
        var expectedNewStart = RecordingSegmentTiming.ReadStart(newFileName, TimeZoneInfo.Local)!.Value;
        var expectedOldStart = RecordingSegmentTiming.ReadStart("2026-12-19_20-00-00-000000.mp4.mp4", TimeZoneInfo.Local)!.Value;
        Assert.Equal(expectedNewStart, newSegment.GetProperty("startedAtUtc").GetDateTimeOffset());
        Assert.Equal(expectedNewStart.AddMilliseconds(200), newSegment.GetProperty("endedAtUtc").GetDateTimeOffset());
        Assert.Equal(expectedOldStart, oldSegment.GetProperty("startedAtUtc").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, oldSegment.GetProperty("endedAtUtc").ValueKind);
        Assert.Equal(newSegment.GetProperty("id").GetGuid(), segments[0].GetProperty("id").GetGuid());

        await db.CameraRecordingSegments.Where(segment => segment.RecordingId == recording.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(segment => segment.StartedAtUtc, recording.StartedAtUtc)
                .SetProperty(segment => segment.EndedAtUtc, DateTimeOffset.UtcNow));
        using (var history = await client.GetAsync(url))
        {
            using var historicalResult = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
            var historicalSegments = historicalResult.RootElement.GetProperty("items")[0]
                .GetProperty("segments").EnumerateArray().ToArray();
            Assert.Equal(expectedNewStart, historicalSegments[0].GetProperty("startedAtUtc").GetDateTimeOffset());
            Assert.Equal(expectedNewStart.AddMilliseconds(200), historicalSegments[0].GetProperty("endedAtUtc").GetDateTimeOffset());
            Assert.Equal(expectedOldStart, historicalSegments[1].GetProperty("startedAtUtc").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, historicalSegments[1].GetProperty("endedAtUtc").ValueKind);
        }
        var newSegmentId = newSegment.GetProperty("id").GetGuid();
        await db.CameraRecordingSegments.Where(segment => segment.Id == newSegmentId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(segment => segment.StartedAtUtc, expectedNewStart)
                .SetProperty(segment => segment.EndedAtUtc, (DateTimeOffset?)null));
        using (var refreshed = await client.GetAsync(url))
        {
            using var refreshedResult = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync());
            var refreshedSegment = refreshedResult.RootElement.GetProperty("items")[0]
                .GetProperty("segments")[0];
            Assert.Equal(expectedNewStart.AddMilliseconds(200), refreshedSegment.GetProperty("endedAtUtc").GetDateTimeOffset());
        }
        foreach (var segment in new[] { newSegment, oldSegment })
        {
            var segmentUrl = $"{url}/{recording.Id}/{segment.GetProperty("id").GetGuid()}";
            using var download = await client.GetAsync(segmentUrl);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("video/mp4", download.Content.Headers.ContentType?.MediaType);
            if (segment.GetProperty("id").GetGuid() == newSegment.GetProperty("id").GetGuid())
            {
                Assert.Equal(newFileName, download.Content.Headers.ContentDisposition?.FileNameStar);
                Assert.Equal(recordingBytes, await download.Content.ReadAsByteArrayAsync());
            }

            using var preview = await client.GetAsync($"{segmentUrl}?preview=true");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Equal("video/mp4", preview.Content.Headers.ContentType?.MediaType);
            Assert.Null(preview.Content.Headers.ContentDisposition);
            if (segment.GetProperty("id").GetGuid() == newSegment.GetProperty("id").GetGuid())
            {
                Assert.Equal(recordingBytes.Length + 64, preview.Content.Headers.ContentLength);
                using var indexRequest = new HttpRequestMessage(HttpMethod.Get, $"{segmentUrl}?preview=true");
                indexRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(indexOffset, indexOffset + 7);
                using var indexResponse = await client.SendAsync(indexRequest);
                Assert.Equal(HttpStatusCode.PartialContent, indexResponse.StatusCode);
                Assert.Equal(new byte[] { 0, 0, 0, 64, (byte)'s', (byte)'i', (byte)'d', (byte)'x' },
                    await indexResponse.Content.ReadAsByteArrayAsync());
            }

            using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, $"{segmentUrl}?preview=true");
            rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
            using var rangedPreview = await client.SendAsync(rangeRequest);
            Assert.Equal(HttpStatusCode.PartialContent, rangedPreview.StatusCode);
            Assert.Equal(2, (await rangedPreview.Content.ReadAsByteArrayAsync()).Length);
        }

        var previewUrl = $"{url}/{recording.Id}/{newSegment.GetProperty("id").GetGuid()}?preview=true";
        for (var i = 0; i < 550; i++)
        {
            using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, previewUrl);
            rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
            using var response = await client.SendAsync(rangeRequest);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        }
        using var session = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_DeleteSegmentPreservesOtherFilesAndEmptySession()
    {
        using var client = await LoginAsync();
        var room = new Room { Name = $"片段删除-{Guid.NewGuid():N}" };
        var otherRoom = new Room { Name = $"其他教室-{Guid.NewGuid():N}" };
        var recording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed, SizeBytes = 5
        };
        var otherRecording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed
        };
        var first = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "first.mp4", SizeBytes = 2 };
        var second = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "second.mp4", SizeBytes = 3 };
        var directory = Path.Combine(factory.RecordingDirectory, recording.DirectoryName);
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, first.FileName), [1, 2]);
        await File.WriteAllBytesAsync(Path.Combine(directory, second.FileName), [3, 4, 5]);
        await using (var setup = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            setup.Rooms.AddRange(room, otherRoom);
            setup.CameraRecordings.AddRange(recording, otherRecording);
            setup.CameraRecordingSegments.AddRange(first, second);
            await setup.SaveChangesAsync();
        }

        var url = $"/api/rooms/{room.Id}/camera/recordings/{recording.Id}";
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.DeleteAsync($"/api/rooms/{otherRoom.Id}/camera/recordings/{recording.Id}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.DeleteAsync($"/api/rooms/{room.Id}/camera/recordings/{otherRecording.Id}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{url}?onlyIfEmpty=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{url}/{first.Id}")).StatusCode);
        Assert.True(File.Exists(Path.Combine(directory, first.FileName)));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{url}/{first.Id}")).StatusCode);
        using (var trashDownload = await client.GetAsync($"/api/camera/recordings/trash/{first.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, trashDownload.StatusCode);
            Assert.Equal(new byte[] { 1, 2 }, await trashDownload.Content.ReadAsByteArrayAsync());
        }
        Assert.True(File.Exists(Path.Combine(directory, second.FileName)));
        using (var download = await client.GetAsync($"{url}/{second.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(new byte[] { 3, 4, 5 }, await download.Content.ReadAsByteArrayAsync());
        }
        await using (var verify = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            var stored = await verify.CameraRecordings.AsNoTracking().Include(item => item.Segments)
                .SingleAsync(item => item.Id == recording.Id);
            Assert.Equal(3, stored.SizeBytes);
            Assert.Equal(second.Id, Assert.Single(stored.Segments).Id);
        }

        File.Delete(Path.Combine(directory, second.FileName));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}/{second.Id}")).StatusCode);
        await using (var verify = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            var stored = await verify.CameraRecordings.AsNoTracking().Include(item => item.Segments)
                .SingleAsync(item => item.Id == recording.Id);
            Assert.Equal(0, stored.SizeBytes);
            Assert.Empty(stored.Segments);
        }
        var untracked = Path.Combine(directory, "untracked.mp4");
        await File.WriteAllBytesAsync(untracked, [9]);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{url}?onlyIfEmpty=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(url)).StatusCode);
        Assert.True(File.Exists(untracked));
        File.Delete(untracked);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}?onlyIfEmpty=true")).StatusCode);
        Assert.True(Directory.Exists(directory));
        await using var final = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await final.CameraRecordings.AnyAsync(item => item.Id == recording.Id));
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsync($"/api/camera/recordings/trash/{first.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{url}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/camera/recordings/trash/{first.Id}")).StatusCode);
        Assert.False(File.Exists(Path.Combine(directory, first.FileName)));
    }

    [Fact]
    public async Task CameraRecordings_PermanentDeletePreservesFileReferencedByAnotherSession()
    {
        using var client = await LoginAsync();
        var room = new Room { Name = $"共享文件-{Guid.NewGuid():N}" };
        var directoryName = Guid.NewGuid().ToString("N");
        CameraRecording Recording(string name) => new()
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = name,
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed
        };
        var first = Recording(directoryName);
        var second = Recording(OperatingSystem.IsWindows() ? directoryName.ToUpperInvariant() : directoryName);
        var deleted = new CameraRecordingSegment { RecordingId = first.Id, FileName = "video.mp4", SizeBytes = 1 };
        var retained = new CameraRecordingSegment { RecordingId = second.Id, FileName = "video.mp4", SizeBytes = 1 };
        var directory = Path.Combine(factory.RecordingDirectory, directoryName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "video.mp4");
        await File.WriteAllBytesAsync(path, [1]);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        db.CameraRecordings.AddRange(first, second);
        db.CameraRecordingSegments.AddRange(deleted, retained);
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/rooms/{room.Id}/camera/recordings/{first.Id}/{deleted.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/camera/recordings/trash/{deleted.Id}")).StatusCode);
        Assert.True(File.Exists(path));
        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync($"/api/rooms/{room.Id}/camera/recordings/{second.Id}/{retained.Id}")).StatusCode);
    }

    [Fact]
    public async Task CameraRecordings_TrashSettingsValidateAndPersist()
    {
        using var client = await LoginAsync();
        var service = factory.Services.GetRequiredService<CameraRecordingService>();
        var original = await service.GetTrashRetentionDaysAsync(CancellationToken.None);
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 0 })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 3651 })).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await client.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 14 })).StatusCode);
            using var response = await client.GetAsync("/api/camera/recordings/trash/settings");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(14, json.RootElement.GetProperty("retentionDays").GetInt32());
        }
        finally
        {
            await service.SetTrashRetentionDaysAsync(original, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CameraRecordings_ActiveRoomCannotBeDeleted()
    {
        using var client = await LoginAsync();
        var room = new Room { Name = $"录像中-{Guid.NewGuid():N}" };
        var recording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = Guid.NewGuid().ToString("N"),
            Status = CameraRecordingStatus.Recording
        };
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        db.CameraRecordings.Add(recording);
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/rooms/{room.Id}")).StatusCode);
        Assert.True(await db.Rooms.AnyAsync(item => item.Id == room.Id));
        Assert.True(await db.CameraRecordings.AnyAsync(item => item.Id == recording.Id));
        await db.CameraRecordings.Where(item => item.Id == recording.Id).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task CameraRecordings_TrashSurvivesRoomDeletionAndExpiresUsingCurrentSetting()
    {
        using var client = await LoginAsync();
        var room = new Room { Name = $"回收站-{Guid.NewGuid():N}" };
        var recording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed
        };
        var segment = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "video.mp4", SizeBytes = 2 };
        var directory = Path.Combine(factory.RecordingDirectory, recording.DirectoryName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, segment.FileName);
        await File.WriteAllBytesAsync(path, [1, 2]);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        db.CameraRecordings.Add(recording);
        db.CameraRecordingSegments.Add(segment);
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{room.Id}")).StatusCode);
        Assert.True(File.Exists(path));
        using (var trash = await client.GetAsync("/api/camera/recordings/trash"))
        {
            using var json = JsonDocument.Parse(await trash.Content.ReadAsStringAsync());
            var entry = json.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == segment.Id);
            Assert.False(entry.GetProperty("canRestore").GetBoolean());
        }
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsync($"/api/camera/recordings/trash/{segment.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/camera/recordings/trash/{segment.Id}")).StatusCode);

        var service = factory.Services.GetRequiredService<CameraRecordingService>();
        var oldDays = await service.GetTrashRetentionDaysAsync(CancellationToken.None);
        try
        {
            await db.TrashedRecordingSegments.Where(item => item.Id == segment.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.DeletedAtUtc, DateTimeOffset.UtcNow.AddDays(-3)));
            await service.SetTrashRetentionDaysAsync(5, CancellationToken.None);
            await service.PurgeExpiredTrashAsync(CancellationToken.None);
            Assert.True(File.Exists(path));
            await service.SetTrashRetentionDaysAsync(2, CancellationToken.None);
            await service.PurgeExpiredTrashAsync(CancellationToken.None);
            Assert.False(File.Exists(path));
            Assert.False(await db.TrashedRecordingSegments.AnyAsync(item => item.Id == segment.Id));
        }
        finally
        {
            await service.SetTrashRetentionDaysAsync(oldDays, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CameraRecordings_DeleteSegmentRejectsActiveAndEscapingPaths()
    {
        using var client = await LoginAsync();
        var room = new Room { Name = $"片段保护-{Guid.NewGuid():N}" };
        var active = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Recording
        };
        var completed = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed
        };
        var activeSegment = new CameraRecordingSegment
            { RecordingId = active.Id, FileName = "active.mp4", SizeBytes = 1 };
        var externalName = $"{Guid.NewGuid():N}.mp4";
        var invalid = new CameraRecordingSegment
            { RecordingId = completed.Id, FileName = $"../{externalName}", SizeBytes = 1 };
        var externalPath = Path.Combine(factory.RecordingDirectory, externalName);
        Directory.CreateDirectory(factory.RecordingDirectory);
        await File.WriteAllBytesAsync(externalPath, [1]);
        await using (var setup = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            setup.Rooms.Add(room);
            setup.CameraRecordings.AddRange(active, completed);
            setup.CameraRecordingSegments.AddRange(activeSegment, invalid);
            await setup.SaveChangesAsync();
        }

        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{url}/{active.Id}/{activeSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError,
            (await client.DeleteAsync($"{url}/{completed.Id}/{invalid.Id}")).StatusCode);
        Assert.True(File.Exists(externalPath));
        await using var verify = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        Assert.True(await verify.CameraRecordingSegments.AnyAsync(item => item.Id == activeSegment.Id));
        Assert.True(await verify.CameraRecordingSegments.AnyAsync(item => item.Id == invalid.Id));
    }

    [Fact]
    public async Task CameraRecordings_StopLogsSegmentGapAndSession()
    {
        using var client = await LoginAsync();
        var room = new Room { Name = "录像日志", CameraRtspUrl = "rtsp://camera.example/live" };
        var services = factory.Services;
        await using var db = await services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
        var recording = await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == room.Id);
        var directory = Path.Combine(recording.StorageRoot!, recording.DirectoryName);
        var (bytes, _, _, _) = RecordingPreviewTests.Recording();
        await File.WriteAllBytesAsync(Path.Combine(directory, "room_2026-12-20_15-58-00-000000.mp4"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(directory, "room_2026-12-20_15-58-05-000000.mp4"), bytes);
        var logger = new CaptureLogger<CameraRecordingService>();
        var service = new CameraRecordingService(
            services.GetRequiredService<IDbContextFactory<ControlDbContext>>(),
            services.GetRequiredService<MediaMtxClient>(),
            services.GetRequiredService<ICameraSecretProtector>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<IHostEnvironment>(),
            logger);

        await service.StopAsync(room.Id, CancellationToken.None);

        Assert.Equal(2, logger.Entries.Count(entry => entry.Message.Contains("Camera recording segment.")));
        var gap = Assert.Single(logger.Entries, entry => entry.Message.Contains("Possible camera recording gap"));
        Assert.Equal(room.Id, gap.Properties["RoomId"]);
        Assert.Equal(recording.Id, gap.Properties["RecordingId"]);
        Assert.Equal(4.8d, (double)gap.Properties["GapSeconds"]!, 3);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("Camera recording finished."));
    }

    [Fact]
    public async Task CameraRecordings_ReconcilesMissingPathWithoutDiscardingSegments()
    {
        using var client = await LoginAsync();
        var room = new Room
        {
            Name = "录像对账",
            Building = "测试楼",
            Floor = "一楼",
            CameraRtspUrl = "rtsp://192.168.1.64:554/stream"
        };
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
        var recording = await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == room.Id);
        var directory = Path.Combine(recording.StorageRoot!, recording.DirectoryName);
        await File.WriteAllBytesAsync(Path.Combine(directory, "interrupted.mp4"), [1, 2, 3]);
        var service = factory.Services.GetRequiredService<CameraRecordingService>();
        try
        {
            Assert.Equal(0, await service.ReconcileAsync(CancellationToken.None));
            factory.MediaMtxPathGetStatus = HttpStatusCode.ServiceUnavailable;
            await Assert.ThrowsAsync<CameraUnavailableException>(() => service.ReconcileAsync(CancellationToken.None));
            Assert.Equal(CameraRecordingStatus.Recording,
                (await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.Id == recording.Id)).Status);

            factory.MediaMtxPathGetStatus = HttpStatusCode.NotFound;
            Assert.Equal(1, await service.ReconcileAsync(CancellationToken.None));
            var finished = await db.CameraRecordings.AsNoTracking()
                .Include(item => item.Segments).SingleAsync(item => item.Id == recording.Id);
            Assert.Equal(CameraRecordingStatus.Failed, finished.Status);
            Assert.NotNull(finished.EndedAtUtc);
            Assert.Equal(3, finished.SizeBytes);
            var segment = Assert.Single(finished.Segments);
            Assert.Null(segment.EndedAtUtc);
            Assert.Equal(HttpStatusCode.OK,
                (await client.GetAsync($"{url}/{recording.Id}/{segment.Id}")).StatusCode);

            factory.MediaMtxPathGetStatus = null;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
            factory.MediaMtxPathGetStatus = HttpStatusCode.ServiceUnavailable;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsync($"{url}/stop", null)).StatusCode);
            factory.MediaMtxPathGetStatus = HttpStatusCode.NotFound;
            using var interruptedResponse = await client.PostAsync($"{url}/stop", null);
            Assert.Equal(HttpStatusCode.OK, interruptedResponse.StatusCode);
            using var interruptedJson = JsonDocument.Parse(await interruptedResponse.Content.ReadAsStringAsync());
            Assert.False(interruptedJson.RootElement.GetProperty("isRecording").GetBoolean());
            Assert.Equal("Failed", interruptedJson.RootElement.GetProperty("items")[0].GetProperty("status").GetString());
            factory.MediaMtxPathGetStatus = null;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/stop", null)).StatusCode);
        }
        finally
        {
            factory.MediaMtxPathGetStatus = null;
        }
    }

    [Fact]
    public async Task RoomVersion_RejectsStaleUpdateAndDelete()
    {
        using var client = await LoginAsync();
        var building = $"并发楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        var floor = await ReadSingleFloorAsync(client, building);
        var roomName = $"并发教室-{Guid.NewGuid():N}";
        var created = await client.PostAsJsonAsync("/api/rooms", new { name = roomName, building, floor });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // 创建响应只返回公开字段，不暴露摄像头密文等实体列。
        var createdJson = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("cameraPassword", createdJson);
        using var createdDocument = JsonDocument.Parse(createdJson);
        var roomId = createdDocument.RootElement.GetProperty("id").GetGuid();
        var version = createdDocument.RootElement.GetProperty("version").GetInt32();

        var staleUpdate = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}",
            new { name = roomName, building, floor, version = version + 5 });
        Assert.Equal(HttpStatusCode.Conflict, staleUpdate.StatusCode);

        var update = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}",
            new { name = $"{roomName}-改", building, floor, version });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var staleDelete = await client.DeleteAsync($"/api/rooms/{roomId}?version={version}");
        Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);

        var delete = await client.DeleteAsync($"/api/rooms/{roomId}?version={version + 1}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [Fact]
    public async Task DiagnosticsEndpoint_RequiresAdminAndReturnsCounters()
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/diagnostics")).StatusCode);

        using var admin = await LoginAsync();
        var response = await admin.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"pulses\"", json);
        Assert.Contains("\"cameras\"", json);
        Assert.Contains("\"database\"", json);
        Assert.Contains("\"logDirectory\"", json);
    }

    [Fact]
    public async Task BackupEndpoints_RequireAdminAndCreateBackup()
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsync("/api/backups", content: null)).StatusCode);

        using var admin = await LoginAsync();
        var created = await admin.PostAsync("/api/backups", content: null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var json = await admin.GetStringAsync("/api/backups");
        Assert.Contains("roomcontrol-", json);
        Assert.Contains(".db", json);
    }

    [Fact]
    public async Task Serilog_WritesRollingLogFile()
    {
        using var client = factory.CreateClient();
        await client.GetAsync("/health/live");

        string[] files = Directory.Exists(factory.LogDirectory)
            ? Directory.GetFiles(factory.LogDirectory, "api-*.log")
            : [];
        Assert.NotEmpty(files);
    }

    private async Task<HttpClient> LoginAsync()
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return client;
    }

    private static async Task<string> ReadSingleFloorAsync(HttpClient client, string building)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/buildings"));
        var entry = document.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == building);
        return entry.GetProperty("floors")[0].GetProperty("name").GetString()!;
    }

    private static string? ReadCameraPassword(string json, string roomName)
    {
        using var document = JsonDocument.Parse(json);
        var room = document.RootElement.GetProperty("rooms").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == roomName);
        return room.GetProperty("camera").GetProperty("password").GetString();
    }
}
