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
using RoomControl.Api.Realtime;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>集成测试会改写进程级环境变量，因此与其它测试集合串行执行。</summary>
/// <summary>表示Api Integration Collection相关的数据和职责。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ApiIntegrationCollection
{
    /// <summary>编译时常量；初始化值为 "api-integration"。</summary>
    public const string Name = "api-integration";
}

/// <summary>用临时 SQLite 文件启动真实 API，覆盖认证、授权、限流与凭据保护链路。</summary>
public sealed class RoomControlApiFactory : WebApplicationFactory<Program>
{
    /// <summary>编译时常量；初始化值为 "Admin-pass-2026"。</summary>
    public const string AdminPassword = "Admin-pass-2026";

    /// <summary>保存所属实例的root状态。</summary>
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "roomcontrol-api-tests",
        Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _previousEnvironment = [];

    /// <summary>执行Room Control Api Factory的具体处理。</summary>
    public RoomControlApiFactory()
    {
        Directory.CreateDirectory(_root);
        SetEnvironment("ConnectionStrings__RoomControl", $"Data Source={Path.Combine(_root, "roomcontrol.db")}");
        SetEnvironment("ConnectionStrings__Media", $"Data Source={Path.Combine(_root, "roomcontrol.media.db")}");
        // 集成测试使用进程内媒体服务与网关，不依赖外部宿主进程。
        SetEnvironment("MediaHost__Mode", "InProcess");
        SetEnvironment("ControllerGateway__Mode", "InProcess");
        SetEnvironment("RealtimeHost__Mode", "InProcess");
        SetEnvironment("SchedulerHost__Mode", "InProcess");
        SetEnvironment("Authentication__AdminUser", "admin");
        SetEnvironment("Authentication__AdminPassword", AdminPassword);
        SetEnvironment("DataProtection__KeysPath", Path.Combine(
            AppContext.BaseDirectory, "roomcontrol-api-test-keys", Path.GetFileName(_root)));
        SetEnvironment("Security__AllowedOrigins__0", "http://allowed.example");
        SetEnvironment("Diagnostics__LogDirectory", Path.Combine(_root, "logs"));
        SetEnvironment("Camera__MediaMtxWebRtcUrl", "http://mediamtx.test:8889");
        SetEnvironment("Camera__RecordingRoot", Path.Combine(_root, "recordings"));
        SetEnvironment("Camera__MediaMtx__Enabled", "false");
        // 测试模拟跨主机 HTTPS 回调，需要显式开启远程鉴权回调。
        SetEnvironment("Camera__MediaMtx__AllowRemoteAuth", "true");
        // 集成测试共用一个客户端 IP；放宽登录限流，避免用例数量增长后互相误伤。
        SetEnvironment("RateLimiting__LoginPermitLimit", "500");
        // 避免开发者本地的 .env 影响测试配置。
        SetEnvironment("ROOMCONTROL_SKIP_DOTENV", "1");
    }

    /// <summary>获取或设置LogDirectory的当前值。</summary>
    public string LogDirectory => Path.Combine(_root, "logs");
    public string DatabasePath => Path.Combine(_root, "roomcontrol.db");
    public string KeysDirectory => Path.Combine(_root, "keys");

    public void UseRemoteRealtime(string endpoint, string key)
    {
        SetEnvironment("RealtimeHost__Mode", "Remote");
        SetEnvironment("RealtimeHost__Endpoint", endpoint);
        SetEnvironment("RealtimeHost__SharedKey", key);
        SetEnvironment("DataProtection__KeysPath", KeysDirectory);
    }

    public void UseRemoteScheduler(string endpoint, string key)
    {
        SetEnvironment("SchedulerHost__Mode", "Remote");
        SetEnvironment("SchedulerHost__Endpoint", endpoint);
        SetEnvironment("SchedulerHost__SharedKey", key);
    }
    /// <summary>获取或设置RecordingDirectory的当前值。</summary>
    public string RecordingDirectory => Path.Combine(_root, "recordings");
    /// <summary>获取或设置MediaMtxHealthStatus的当前值。</summary>
    public HttpStatusCode MediaMtxHealthStatus { get; set; } = HttpStatusCode.OK;
    /// <summary>获取或设置MediaMtxPathGetStatus的当前值。</summary>
    public HttpStatusCode? MediaMtxPathGetStatus { get; set; }
    /// <summary>模拟 MediaMTX WHEP POST 返回的状态码。</summary>
    public HttpStatusCode WhepStatus { get; set; } = HttpStatusCode.Created;
    /// <summary>模拟 MediaMTX WHEP 成功时的 SDP answer。</summary>
    public string WhepAnswerSdp { get; set; } = "v=0\r\ns=answer";
    /// <summary>模拟 MediaMTX WHEP 失败时的响应正文。</summary>
    public string WhepErrorBody { get; set; } = "";
    /// <summary>模拟 MediaMTX WHEP 成功响应中的上游会话地址。</summary>
    public string? WhepLocation { get; set; } = "http://mediamtx.test:8889/upstream-session";
    /// <summary>记录 MediaMTX 收到的所有外部请求（WHEP 与关闭会话）。</summary>
    public List<(string Method, string Url, string? Body)> MediaMtxRequests { get; } = [];
    /// <summary>模拟托盘管道的命令记录与响应。</summary>
    public FakeTrayCommandClient TrayCommand { get; } = new();

    /// <summary>执行配置Web Host处理。</summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new MediaMtxAuthLoopbackTestStartupFilter());
            services.RemoveAll<ITrayCommandClient>();
            services.AddSingleton<ITrayCommandClient>(TrayCommand);
            // reconciliation：待删除的录像状态核对后台服务注册项。
            var reconciliation = services.Single(item =>
                item.ServiceType == typeof(IHostedService) &&
                item.ImplementationType == typeof(CameraRecordingReconciliationService));
            services.Remove(reconciliation);
            services.RemoveAll<MediaMtxClient>();
            services.AddSingleton(provider => new MediaMtxClient(
                new HttpClient(new MediaMtxStubHandler(
                    () => MediaMtxHealthStatus, () => MediaMtxPathGetStatus, HandleMediaMtxWhepAsync)),
                provider.GetRequiredService<IConfiguration>()));
        });
    }

    /// <summary>处理 WHEP 模拟请求并记录请求内容，供断言上游地址、请求体与会话清理。</summary>
    private async Task<HttpResponseMessage> HandleMediaMtxWhepAsync(HttpRequestMessage request)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
        lock (MediaMtxRequests)
        {
            MediaMtxRequests.Add((request.Method.Method, request.RequestUri!.ToString(), body));
        }

        if (request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/whep", StringComparison.Ordinal))
        {
            if ((int)WhepStatus is >= 200 and < 300)
            {
                var response = new HttpResponseMessage(WhepStatus)
                {
                    Content = new StringContent(WhepAnswerSdp, Encoding.UTF8, "application/sdp")
                };
                if (!string.IsNullOrEmpty(WhepLocation))
                {
                    response.Headers.Location = new Uri(WhepLocation, UriKind.RelativeOrAbsolute);
                }
                return response;
            }

            return new HttpResponseMessage(WhepStatus)
            {
                Content = new StringContent(WhepErrorBody, Encoding.UTF8, "application/json")
            };
        }

        if (request.Method == HttpMethod.Delete)
        {
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    /// <summary>释放Dispose。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            RestoreEnvironment();
        }
    }

    /// <summary>表示Media Mtx Auth Loopback Test Startup Filter相关的数据和职责。</summary>
    internal sealed class MediaMtxAuthLoopbackTestStartupFilter : IStartupFilter
    {
        /// <summary>执行配置Configure处理。</summary>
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

    /// <summary>执行Restore Environment的具体处理。</summary>
    private void RestoreEnvironment()
    {
        foreach (var (name, value) in _previousEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    /// <summary>设置Environment。</summary>
    private void SetEnvironment(string name, string value)
    {
        _previousEnvironment.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>模拟托盘命名管道客户端，记录 API 发出的模块控制命令。</summary>
    public sealed class FakeTrayCommandClient : ITrayCommandClient
    {
        /// <summary>已发送的命令列表。</summary>
        public List<string> Commands { get; } = [];
        /// <summary>管道返回的单行响应。</summary>
        public string Response { get; set; } = "ok:操作已执行。";
        /// <summary>可选异常，用于模拟无法连接托盘。</summary>
        public Exception? Error { get; set; }

        /// <summary>记录命令并返回预设响应。</summary>
        public Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            if (Error is not null)
            {
                throw Error;
            }

            return Task.FromResult<string?>(Response);
        }
    }

    /// <summary>表示Media Mtx Stub Handler相关的数据和职责。</summary>
    /// <summary>执行Media Mtx Stub Handler的具体处理。</summary>
    private sealed class MediaMtxStubHandler(
        Func<HttpStatusCode> healthStatus,
        Func<HttpStatusCode?> pathGetStatus,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> externalHandler) : HttpMessageHandler
    {
        private readonly Dictionary<string, (bool Record, string RecordPath)> _paths = [];

        /// <summary>发送Send并处理远端响应。</summary>
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/v3/info")
            {
                return new HttpResponseMessage(healthStatus())
                {
                    Content = JsonContent.Create(new { version = "v1.23.0" })
                };
            }

            // path：文件或资源的完整路径。
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v3/paths/list")
                return new HttpResponseMessage(healthStatus());
            if (!path.StartsWith("/v3/config/paths/", StringComparison.Ordinal))
                return await externalHandler(request);

            // name：用于匹配或展示的名称。
            var name = path[(path.LastIndexOf('/') + 1)..];
            /// <summary>验证Api Integration Tests相关行为及约束。</summary>
            // body：保存body值。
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
                    // existing：保存existing值。
                    var existing = _paths.GetValueOrDefault(name);
                    // record：保存record值。
                    var record = body!.RootElement.TryGetProperty("record", out var recordValue)
                        ? recordValue.GetBoolean() : existing.Record;
                    // recordPath：record Path文件或目录路径。
                    var recordPath = body.RootElement.TryGetProperty("recordPath", out var pathValue)
                        ? pathValue.GetString()! : existing.RecordPath ?? "";
                    _paths[name] = (record, recordPath);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
        }
    }
}

/// <summary>验证真实请求管线上的认证、权限、CSRF 纵深与摄像头凭据保护。</summary>
/// <summary>验证Api Integration Tests对应的测试场景及约束。</summary>
/// <summary>验证Api Integration Tests相关行为及约束。</summary>
/// <summary>验证Api Integration Tests对应的测试场景及约束。</summary>
[Collection(ApiIntegrationCollection.Name)]
public sealed class ApiIntegrationTests(RoomControlApiFactory factory) : IClassFixture<RoomControlApiFactory>
{
    /// <summary>执行Media Mtx Health_Is Anonymous And Not Cached的具体处理。</summary>
    [Fact]
    public async Task MediaMtxHealth_IsAnonymousAndNotCached()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await client.GetAsync("/health/mediamtx");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        // body：保存body值。
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", body.RootElement.GetProperty("status").GetString());
    }

    /// <summary>执行Media Mtx Health_When Control Api Fails_Returns Unavailable的具体处理。</summary>
    [Fact]
    public async Task MediaMtxHealth_WhenControlApiFails_ReturnsUnavailable()
    {
        factory.MediaMtxHealthStatus = HttpStatusCode.ServiceUnavailable;
        try
        {
            // client：远程通信客户端。
            using var client = factory.CreateClient();
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await client.GetAsync("/health/mediamtx");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        finally
        {
            factory.MediaMtxHealthStatus = HttpStatusCode.OK;
        }
    }

    /// <summary>执行Media Mtx Version_Requires Login And Returns Current Version的具体处理。</summary>
    [Fact]
    public async Task MediaMtxVersion_RequiresLoginAndReturnsCurrentVersion()
    {
        // anonymous：保存anonymous值。
        using var anonymous = factory.CreateClient();
        // denied：保存denied值。
        using var denied = await anonymous.GetAsync("/api/mediamtx/version");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await client.GetAsync("/api/mediamtx/version");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        // body：保存body值。
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("v1.23.0", body.RootElement.GetProperty("version").GetString());
    }

    /// <summary>执行Media Mtx Version_When Control Api Fails_Returns Unavailable的具体处理。</summary>
    [Fact]
    public async Task MediaMtxVersion_WhenControlApiFails_ReturnsUnavailable()
    {
        factory.MediaMtxHealthStatus = HttpStatusCode.ServiceUnavailable;
        try
        {
            // client：异步操作返回的 远程通信客户端。
            using var client = await LoginAsync();
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await client.GetAsync("/api/mediamtx/version");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            factory.MediaMtxHealthStatus = HttpStatusCode.OK;
        }
    }

    /// <summary>执行Anonymous Api Request_Returns Unauthorized的具体处理。</summary>
    [Fact]
    public async Task AnonymousApiRequest_ReturnsUnauthorized()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.GetAsync("/api/rooms");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>执行执行登录_With Wrong Password_Returns Unauthorized处理。</summary>
    [Fact]
    public async Task Login_WithWrongPassword_ReturnsUnauthorized()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = "wrong-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>执行执行登录Over Https_Issues Secure Cookie处理。</summary>
    [Fact]
    public async Task LoginOverHttps_IssuesSecureCookie()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(
            response.Headers.GetValues("Set-Cookie"),
            cookie => cookie.Contains("Secure", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>执行Ui Preferences_Are Saved For The Current User Only的具体处理。</summary>
    [Fact]
    public async Task UiPreferences_AreSavedForTheCurrentUserOnly()
    {
        // admin：保存admin值。
        using var admin = await LoginAsync();
        using (var initial = JsonDocument.Parse(await admin.GetStringAsync("/api/auth/ui-preferences")))
        {
            Assert.Equal(JsonValueKind.Null, initial.RootElement.GetProperty("preferences").ValueKind);
        }

        // saved：保存saved值。
        var saved = await admin.PutAsJsonAsync(
            "/api/auth/ui-preferences",
            new { preferences = new { theme = "ocean", railCollapsed = true } });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using (var loaded = JsonDocument.Parse(await admin.GetStringAsync("/api/auth/ui-preferences")))
        {
            // preferences：保存preferences值。
            var preferences = loaded.RootElement.GetProperty("preferences");
            Assert.Equal("ocean", preferences.GetProperty("theme").GetString());
            Assert.True(preferences.GetProperty("railCollapsed").GetBoolean());
        }
        Assert.DoesNotContain(
            "/api/auth/ui-preferences",
            await admin.GetStringAsync("/api/logs?limit=100"),
            StringComparison.OrdinalIgnoreCase);

        // username：保存username值。
        var username = $"preferences-viewer-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync(
                "/api/users",
                new { username, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        // viewer：保存viewer值。
        using var viewer = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await viewer.PostAsJsonAsync(
                "/api/auth/login",
                new { username, password = "viewer-pass" })).StatusCode);
        // viewerPreferences：保存viewer Preferences值。
        using var viewerPreferences = JsonDocument.Parse(
            await viewer.GetStringAsync("/api/auth/ui-preferences"));
        Assert.Equal(
            JsonValueKind.Null,
            viewerPreferences.RootElement.GetProperty("preferences").ValueKind);
    }

    /// <summary>执行Ui Preferences_Rejects Non Object Payload的具体处理。</summary>
    [Fact]
    public async Task UiPreferences_RejectsNonObjectPayload()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.PutAsJsonAsync(
            "/api/auth/ui-preferences",
            new { preferences = new[] { "invalid" } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>执行Responses_Contain Security Headers的具体处理。</summary>
    [Fact]
    public async Task Responses_ContainSecurityHeaders()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("same-origin", response.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.Equal("same-origin", response.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        // csp：保存csp值。
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("frame-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        // connect-src 只放行同源与当前主机，不再允许任意 ws/wss 主机。
        Assert.Contains("connect-src 'self' ws://", csp);
        Assert.DoesNotContain("ws: ", csp);
    }

    /// <summary>执行Cross Site Origin_Is Rejected的具体处理。</summary>
    [Fact]
    public async Task CrossSiteOrigin_IsRejected()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();

        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/buildings")
        {
            Content = JsonContent.Create(new { name = $"跨站楼栋-{Guid.NewGuid():N}", floorCount = 0 })
        };
        request.Headers.Add("Origin", "http://evil.example");

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("ws", "http://localhost", HttpStatusCode.Unauthorized)]
    [InlineData("wss", "https://localhost", HttpStatusCode.Unauthorized)]
    [InlineData("ws", "http://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("wss", "https://evil.example", HttpStatusCode.Forbidden)]
    /// <summary>执行Forwarded Web Socket Origin_Is Validated Against Http Origin的具体处理。</summary>
    [InlineData("ws", "https://localhost", HttpStatusCode.Forbidden)]
    /// <summary>执行Forwarded Web Socket Origin_Is Validated Against Http Origin的具体处理。</summary>
    [InlineData("wss", "http://localhost", HttpStatusCode.Forbidden)]
    public async Task ForwardedWebSocketOrigin_IsValidatedAgainstHttpOrigin(
        string forwardedProto, string origin, HttpStatusCode expected)
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();
        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(HttpMethod.Get, RealtimeProtocol.Path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        // response：异步操作返回的 远端或方法返回的响应对象。
        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
    }

    /// <summary>实时 WebSocket 通道支持订阅教室与心跳应答。</summary>
    [Fact]
    public async Task ForwardedWebSocket_CanSubscribeRoomAndPing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectControlSocketAsync("admin", RoomControlApiFactory.AdminPassword);
        var roomId = await CreateRoomAsync();

        await SendJsonAsync(
            socket,
            $"{{\"type\":\"subscribe.room\",\"requestId\":\"1\",\"roomId\":\"{roomId}\"}}",
            timeout.Token);
        using (var ack = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());
            Assert.Equal("1", ack.RootElement.GetProperty("requestId").GetString());
        }

        await SendJsonAsync(socket, "{\"type\":\"ping\",\"requestId\":\"2\"}", timeout.Token);
        using (var pong = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
            Assert.Equal("2", pong.RootElement.GetProperty("requestId").GetString());
        }
    }

    /// <summary>订阅教室后能通过纯 WebSocket 收到实时事件推送。</summary>
    [Fact]
    public async Task ForwardedWebSocket_ReceivesPublishedRoomEvent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectControlSocketAsync("admin", RoomControlApiFactory.AdminPassword);
        var roomId = await CreateRoomAsync();
        await SendJsonAsync(
            socket,
            $"{{\"type\":\"subscribe.room\",\"requestId\":\"1\",\"roomId\":\"{roomId}\"}}",
            timeout.Token);
        using (var ack = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());
        }

        var notifier = factory.Services.GetRequiredService<IRealtimeNotifier>();
        await notifier.PublishToRoomAsync(
            roomId,
            RealtimeEvents.JoinStateChanged,
            new { controllerId = Guid.NewGuid(), joinNumber = 6, value = true, epoch = "epoch-1", version = 3L },
            timeout.Token);

        using var message = await ReceiveJsonAsync(socket, timeout.Token);
        Assert.Equal("event", message.RootElement.GetProperty("type").GetString());
        Assert.Equal("joinStateChanged", message.RootElement.GetProperty("event").GetString());
        var payload = message.RootElement.GetProperty("payload");
        Assert.Equal(6, payload.GetProperty("joinNumber").GetInt32());
        Assert.True(payload.GetProperty("value").GetBoolean());
        Assert.Equal(3, payload.GetProperty("version").GetInt64());
    }

    /// <summary>批量订阅一次消息可订阅多个真实教室，并忽略不存在的教室。</summary>
    [Fact]
    public async Task ForwardedWebSocket_BatchSubscribeSubscribesExistingRoomsOnly()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectControlSocketAsync("admin", RoomControlApiFactory.AdminPassword);
        var roomId = await CreateRoomAsync();
        await SendJsonAsync(
            socket,
            $"{{\"type\":\"subscribe.rooms\",\"requestId\":\"b1\",\"roomIds\":[\"{roomId}\",\"{Guid.NewGuid()}\"]}}",
            timeout.Token);
        using (var ack = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());
            Assert.Equal("b1", ack.RootElement.GetProperty("requestId").GetString());
        }

        var notifier = factory.Services.GetRequiredService<IRealtimeNotifier>();
        await notifier.PublishToRoomAsync(
            roomId,
            RealtimeEvents.JoinStateChanged,
            new { joinNumber = 1, value = true },
            timeout.Token);
        using var message = await ReceiveJsonAsync(socket, timeout.Token);
        Assert.Equal("joinStateChanged", message.RootElement.GetProperty("event").GetString());
    }

    /// <summary>订阅不存在的教室返回 not_found 错误，不会在服务端创建订阅或分组。</summary>
    [Fact]
    public async Task ForwardedWebSocket_SubscribeUnknownRoomReturnsNotFound()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectControlSocketAsync("admin", RoomControlApiFactory.AdminPassword);
        await SendJsonAsync(
            socket,
            $"{{\"type\":\"subscribe.room\",\"requestId\":\"n1\",\"roomId\":\"{Guid.NewGuid()}\"}}",
            timeout.Token);
        using (var error = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("error", error.RootElement.GetProperty("type").GetString());
            Assert.Equal("n1", error.RootElement.GetProperty("requestId").GetString());
            Assert.Equal("not_found", error.RootElement.GetProperty("code").GetString());
            Assert.Equal("教室不存在。", error.RootElement.GetProperty("message").GetString());
        }

        await SendJsonAsync(socket, "{\"type\":\"ping\",\"requestId\":\"n2\"}", timeout.Token);
        using (var pong = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
        }
    }

    /// <summary>管理员订阅不存在的中控返回 not_found 错误。</summary>
    [Fact]
    public async Task ForwardedWebSocket_SubscribeUnknownTrafficReturnsNotFound()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectControlSocketAsync("admin", RoomControlApiFactory.AdminPassword);
        await SendJsonAsync(
            socket,
            $"{{\"type\":\"subscribe.traffic\",\"requestId\":\"c1\",\"controllerId\":\"{Guid.NewGuid()}\"}}",
            timeout.Token);
        using (var error = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("error", error.RootElement.GetProperty("type").GetString());
            Assert.Equal("c1", error.RootElement.GetProperty("requestId").GetString());
            Assert.Equal("not_found", error.RootElement.GetProperty("code").GetString());
            Assert.Equal("中控不存在。", error.RootElement.GetProperty("message").GetString());
        }
    }

    /// <summary>非管理员订阅中控通讯只收到 forbidden 错误，连接保持可继续使用。</summary>
    [Fact]
    public async Task ForwardedWebSocket_NonAdminTrafficSubscriptionReturnsForbidden()
    {
        using var admin = await LoginAsync();
        var username = $"viewer-{Guid.NewGuid():N}";
        using var created = await admin.PostAsJsonAsync(
            "/api/users",
            new { username, password = "viewer-pass", role = "viewer", isActive = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectControlSocketAsync(username, "viewer-pass");
        await SendJsonAsync(
            socket,
            $"{{\"type\":\"subscribe.traffic\",\"requestId\":\"t1\",\"controllerId\":\"{Guid.NewGuid()}\"}}",
            timeout.Token);
        using (var error = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("error", error.RootElement.GetProperty("type").GetString());
            Assert.Equal("t1", error.RootElement.GetProperty("requestId").GetString());
            Assert.Equal("forbidden", error.RootElement.GetProperty("code").GetString());
            Assert.Equal("只有管理员可以查看通讯数据。", error.RootElement.GetProperty("message").GetString());
        }

        await SendJsonAsync(socket, "{\"type\":\"ping\",\"requestId\":\"t2\"}", timeout.Token);
        using (var pong = await ReceiveJsonAsync(socket, timeout.Token))
        {
            Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
            Assert.Equal("t2", pong.RootElement.GetProperty("requestId").GetString());
        }
    }

    /// <summary>执行配置d Allowed Origin_Is Accepted处理。</summary>
    [Fact]
    public async Task ConfiguredAllowedOrigin_IsAccepted()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();

        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/buildings")
        {
            Content = JsonContent.Create(new { name = $"代理楼栋-{Guid.NewGuid():N}", floorCount = 0 })
        };
        request.Headers.Add("Origin", "http://allowed.example");

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    /// <summary>执行Viewer_Cannot Create Building的具体处理。</summary>
    [Fact]
    public async Task Viewer_CannotCreateBuilding()
    {
        // admin：保存admin值。
        using var admin = await LoginAsync();
        // username：保存username值。
        var username = $"viewer-{Guid.NewGuid():N}";
        // created：保存created值。
        var created = await admin.PostAsJsonAsync(
            "/api/users",
            new { username, password = "viewer-pass", role = "viewer", isActive = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // viewer：保存viewer值。
        using var viewer = factory.CreateClient();
        // login：保存login值。
        var login = await viewer.PostAsJsonAsync(
            "/api/auth/login",
            new { username, password = "viewer-pass" });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await viewer.PostAsJsonAsync(
            "/api/buildings",
            new { name = $"观看员楼栋-{Guid.NewGuid():N}", floorCount = 0 });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        // groupId：group Id唯一标识。
        var groupId = Guid.NewGuid();
        // missingTask：保存missing Task值。
        var missingTask = await admin.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.NotFound, missingTask.StatusCode);
        // forbidden：保存forbidden值。
        var forbidden = await viewer.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    /// <summary>执行Assert Admin Can Run Paused Schedule Once的具体处理。</summary>
    private async Task AssertAdminCanRunPausedScheduleOnceAsync(HttpClient client)
    {
        // contextFactory：保存context Factory值。
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        // mappingId：mapping Id唯一标识。
        Guid mappingId;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = $"一次执行-{Guid.NewGuid():N}" };
            // controller：新创建的 当前控制器对象。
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

        // scheduleService：schedule Service业务服务。
        var scheduleService = factory.Services.GetRequiredService<ScheduleService>();
        // created：保存created值。
        var created = await scheduleService.CreateGroupAsync(
            [mappingId],
            $"立即执行-{Guid.NewGuid():N}",
            ScheduleKind.Weekly,
            null,
            1,
            TimeSpan.Zero,
            CancellationToken.None);
        // groupId：group Id唯一标识。
        var groupId = created[0].GroupId!.Value;
        // scheduleId：schedule Id唯一标识。
        var scheduleId = created[0].Id;
        // nextRunAtUtc：next Run At Utc UTC 时间。
        var nextRunAtUtc = created[0].NextRunAtUtc;

        async Task<ScheduleExecution[]> WaitForExecutionsAsync(int count)
        {
            // deadline：保存deadline值。
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            // found：保存found值。
            ScheduleExecution[] found = [];
            while (DateTimeOffset.UtcNow < deadline)
            {
                // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
                await using var db = await contextFactory.CreateDbContextAsync();
                found = await db.ScheduleExecutions.AsNoTracking()
                    .Where(item => item.ScheduleId == scheduleId)
                    .ToArrayAsync();
                if (found.Length >= count && found.All(item => item.CompletedAtUtc is not null))
                {
                    // found：保存found值。
                    return found;
                }

                await Task.Delay(50);
            }

            // found：保存found值。
            return found;
        }

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using (var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(groupId, payload.RootElement.GetProperty("groupId").GetGuid());
            Assert.Equal(1, payload.RootElement.GetProperty("targetCount").GetInt32());
        }

        // executions：保存executions值。
        var executions = await WaitForExecutionsAsync(1);
        // execution：保存execution值。
        var execution = Assert.Single(executions);
        Assert.Equal("Failed", execution.Status);

        await using (var activeDb = await contextFactory.CreateDbContextAsync())
        {
            // activeSchedule：保存active Schedule值。
            var activeSchedule = await activeDb.Schedules.SingleAsync(item => item.Id == scheduleId);
            Assert.True(activeSchedule.Enabled);
            Assert.Equal(nextRunAtUtc, activeSchedule.NextRunAtUtc);
        }

        await scheduleService.SetGroupEnabledAsync(groupId, false, CancellationToken.None);
        // pausedResponse：保存响应结果。
        var pausedResponse = await client.PostAsync($"/api/schedules/groups/{groupId}/run", content: null);
        Assert.Equal(HttpStatusCode.Accepted, pausedResponse.StatusCode);
        // pausedExecutions：保存paused Executions值。
        var pausedExecutions = await WaitForExecutionsAsync(2);
        Assert.Equal(2, pausedExecutions.Length);
        Assert.All(pausedExecutions, item => Assert.Equal("Failed", item.Status));

        // verifyDb：保存verify Db值。
        await using var verifyDb = await contextFactory.CreateDbContextAsync();
        // schedule：异步操作返回的 当前计划或计划项。
        var schedule = await verifyDb.Schedules.SingleAsync(item => item.Id == scheduleId);
        Assert.False(schedule.Enabled);
        Assert.Null(schedule.NextRunAtUtc);
    }

    /// <summary>执行Admin_Can Create Building And Room_And Audit Log Records It的具体处理。</summary>
    [Fact]
    public async Task Admin_CanCreateBuildingAndRoom_AndAuditLogRecordsIt()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"测试楼-{Guid.NewGuid():N}";
        // created：保存created值。
        var created = await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // room：当前关联的教室。
        var room = $"教室-{Guid.NewGuid():N}";
        // roomResponse：保存响应结果。
        var roomResponse = await client.PostAsJsonAsync(
            "/api/rooms",
            new { name = room, building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);

        // logs：保存logs值。
        var logs = await client.GetStringAsync("/api/logs?limit=100");
        // document：已解析的结构化文档。
        using var document = JsonDocument.Parse(logs);
        Assert.Contains(
            document.RootElement.GetProperty("items").EnumerateArray(),
            entry => entry.GetProperty("statusCode").GetInt32() == (int)HttpStatusCode.Created &&
                entry.GetProperty("actor").GetString() == "admin");

        await AssertAdminCanRunPausedScheduleOnceAsync(client);
    }

    /// <summary>执行Logs_Are Paged Filtered And Counted On Server的具体处理。</summary>
    [Fact]
    public async Task Logs_ArePagedFilteredAndCountedOnServer()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // marker：保存marker值。
        var marker = $"分页楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = marker, floorCount = 0 })).StatusCode);
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = $"{marker}-2", floorCount = 0 })).StatusCode);

        // first：保存first值。
        var first = JsonDocument.Parse(await client.GetStringAsync("/api/logs?limit=1&offset=0"));
        // second：保存second值。
        var second = JsonDocument.Parse(await client.GetStringAsync("/api/logs?limit=1&offset=1"));
        Assert.Equal(1, first.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(1, second.RootElement.GetProperty("items").GetArrayLength());
        Assert.True(first.RootElement.GetProperty("total").GetInt32() >= 2);
        Assert.NotEqual(
            first.RootElement.GetProperty("items")[0].GetProperty("id").GetString(),
            second.RootElement.GetProperty("items")[0].GetProperty("id").GetString());

        // filtered：保存filtered值。
        using var filtered = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/logs?limit=50&q={Uri.EscapeDataString(marker)}"));
        Assert.All(
            filtered.RootElement.GetProperty("items").EnumerateArray(),
            item => Assert.Contains(marker, item.GetProperty("target").GetString()));

        // counts：保存counts值。
        using var counts = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/logs/counts?q={Uri.EscapeDataString(marker)}"));
        Assert.True(counts.RootElement.GetProperty("total").GetInt32() >= 1);
        Assert.Contains(
            counts.RootElement.GetProperty("categories").EnumerateArray(),
            item => item.GetProperty("category").GetString() == "configuration" &&
                item.GetProperty("count").GetInt32() >= 1);

        // from：保存from值。
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"));
        // to：保存to值。
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(1).ToString("O"));
        // days：保存days值。
        using var days = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/logs/days?from={from}&to={to}&utcOffsetMinutes=0"));
        Assert.True(days.RootElement.GetArrayLength() >= 1);
    }

    /// <summary>执行Room State Snapshot_Returns Epoch Version And Joined Controller的具体处理。</summary>
    [Fact]
    public async Task RoomStateSnapshot_ReturnsEpochVersionAndJoinedController()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"状态楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // roomName：保存名称。
        var roomName = $"状态教室-{Guid.NewGuid():N}";
        // createdRoom：保存created Room值。
        using var createdRoom = JsonDocument.Parse(
            await (await client.PostAsJsonAsync("/api/rooms", new { name = roomName, building, floor }))
                .Content.ReadAsStringAsync());
        // roomId：当前教室的唯一标识。
        var roomId = createdRoom.RootElement.GetProperty("id").GetGuid();

        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        Guid controllerId;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            var controller = new RoomControl.Api.Models.Controller
            {
                RoomId = roomId,
                Name = "disabled-test-controller",
                Host = "127.0.0.1",
                Enabled = false
            };
            db.Controllers.Add(controller);
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        // snapshot：保存snapshot值。
        using var snapshot = JsonDocument.Parse(
            await client.GetStringAsync($"/api/rooms/{roomId}/state"));
        Assert.Equal(roomId, snapshot.RootElement.GetProperty("roomId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(snapshot.RootElement.GetProperty("epoch").GetString()));
        Assert.True(snapshot.RootElement.GetProperty("version").GetInt64() >= 0);
        Assert.Equal(controllerId, snapshot.RootElement.GetProperty("controller").GetProperty("id").GetGuid());
    }

    /// <summary>执行Password Policy_Requires Longer Admin And Accepts Eight Character Operator的具体处理。</summary>
    [Fact]
    public async Task PasswordPolicy_RequiresLongerAdminAndAcceptsEightCharacterOperator()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // username：保存username值。
        var username = $"ops-{Guid.NewGuid():N}";

        // tooShort：保存too Short值。
        var tooShort = await client.PostAsJsonAsync(
            "/api/users",
            new { username, password = "short12", role = "operator", isActive = true });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);

        // accepted：保存accepted值。
        var accepted = await client.PostAsJsonAsync(
            "/api/users",
            new { username, password = "eight-ch", role = "operator", isActive = true });
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
    }

    /// <summary>执行Camera Password_Is Encrypted At Rest And Redacted From Default Export的具体处理。</summary>
    [Fact]
    public async Task CameraPassword_IsEncryptedAtRestAndRedactedFromDefaultExport()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"摄像头楼-{Guid.NewGuid():N}";
        await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 });
        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // roomName：保存名称。
        var roomName = $"摄像头教室-{Guid.NewGuid():N}";
        // roomResponse：保存响应结果。
        var roomResponse = await client.PostAsJsonAsync(
            "/api/rooms",
            new { name = roomName, building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);
        // roomDocument：保存room Document值。
        using var roomDocument = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        // roomId：当前教室的唯一标识。
        var roomId = roomDocument.RootElement.GetProperty("id").GetGuid();

        // noCameraCapability：保存no Camera Capability值。
        var noCameraCapability = await client.GetAsync(
            $"/api/rooms/{roomId}/camera/ptz-capability");
        Assert.Equal(HttpStatusCode.NotFound, noCameraCapability.StatusCode);

        // presetId：当前循环迭代出的元素。
        foreach (var presetId in new[] { 5, 6 })
        {
            // savePreset：保存save Preset值。
            var savePreset = await client.PutAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}", null);
            // recallPreset：保存recall Preset值。
            var recallPreset = await client.PostAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall", null);
            Assert.Equal(HttpStatusCode.NotFound, savePreset.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, recallPreset.StatusCode);
        }

        // saveCamera：保存save Camera值。
        var saveCamera = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera",
            new
            {
                rtspUrl = "rtsp://192.168.1.64:554/Streaming/Channels/102",
                username = "camera-admin",
                password = "Camera#2024"
            });
        Assert.Equal(HttpStatusCode.NoContent, saveCamera.StatusCode);

        // invalidPtzDirection：保存invalid Ptz Direction值。
        var invalidPtzDirection = await client.PostAsJsonAsync(
            $"/api/rooms/{roomId}/camera/ptz",
            new { direction = 99, moving = true });
        Assert.Equal(HttpStatusCode.BadRequest, invalidPtzDirection.StatusCode);
        // presetId：当前循环迭代出的元素。
        foreach (var presetId in new[] { 0, 7 })
        {
            // invalidSave：保存invalid Save值。
            var invalidSave = await client.PutAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}", null);
            // invalidRecall：保存invalid Recall值。
            var invalidRecall = await client.PostAsync($"/api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall", null);
            Assert.Equal(HttpStatusCode.BadRequest, invalidSave.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, invalidRecall.StatusCode);
        }

        using (var rooms = JsonDocument.Parse(await client.GetStringAsync("/api/rooms")))
        {
            // camera：保存camera值。
            var camera = rooms.RootElement.EnumerateArray()
                .Single(room => room.GetProperty("id").GetGuid() == roomId)
                .GetProperty("camera");
            Assert.Equal(
                "rtsp://192.168.1.64:554/Streaming/Channels/102",
                camera.GetProperty("cameraRtspUrl").GetString());
            Assert.Equal(
                $"/api/rooms/{roomId}/camera/whep",
                camera.GetProperty("cameraWebRtcUrl").GetString());
            Assert.False(camera.TryGetProperty("password", out _));
        }

        // 旧版 302 跳转端点会把播放令牌暴露在 URL 中，已下线；令牌改由服务端 WHEP 代理内部使用。
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/rooms/{roomId}/camera/webrtc")).StatusCode);

        // playbackToken：通过令牌服务直接签发，供 MediaMTX 回调测试使用。
        Guid adminId;
        string adminSecurityStamp;
        await using (var tokenDb = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            var adminUser = await tokenDb.Users.AsNoTracking().SingleAsync(item => item.Username == "admin");
            adminId = adminUser.Id;
            adminSecurityStamp = adminUser.SecurityStamp;
        }
        var playbackToken = factory.Services.GetRequiredService<MediaMtxPlaybackTokenStore>()
            .Issue(roomId, adminId, adminSecurityStamp);
        var relayToken = factory.Services.GetRequiredService<MediaMtxRelayTokenStore>().Issue(roomId);

        // viewerName：保存名称。
        var viewerName = $"camera-viewer-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(
            "/api/users",
            new { username = viewerName, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        // viewerClient：viewer Client远程通信客户端。
        using var viewerClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await viewerClient.PostAsJsonAsync(
            "/api/auth/login",
            new { username = viewerName, password = "viewer-pass" })).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewerClient.PostAsync(
                $"/api/rooms/{roomId}/camera/whep",
                new StringContent("v=0\r\no=offer", Encoding.UTF8, "application/sdp"))).StatusCode);
        // 非管理员读取教室列表时不返回摄像头地址/用户名与中控主机端口等敏感配置。
        using (var viewerRooms = JsonDocument.Parse(await viewerClient.GetStringAsync("/api/rooms")))
        {
            var viewerRoom = viewerRooms.RootElement.EnumerateArray()
                .Single(room => room.GetProperty("id").GetGuid() == roomId);
            var viewerCamera = viewerRoom.GetProperty("camera");
            Assert.Equal(string.Empty, viewerCamera.GetProperty("cameraRtspUrl").GetString());
            Assert.Equal(string.Empty, viewerCamera.GetProperty("cameraUsername").GetString());
            if (viewerRoom.TryGetProperty("controller", out var viewerController) &&
                viewerController.ValueKind == JsonValueKind.Object)
            {
                Assert.Equal(string.Empty, viewerController.GetProperty("host").GetString());
                Assert.Equal(0, viewerController.GetProperty("port").GetInt32());
            }
        }

        // operatorName：保存名称。
        var operatorName = $"camera-operator-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(
            "/api/users",
            new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        // operatorClient：operator Client远程通信客户端。
        using var operatorClient = factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.NoContent, (await operatorClient.PostAsJsonAsync(
            "/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await operatorClient.GetAsync($"/api/rooms/{roomId}/camera/webrtc")).StatusCode);

        // mediaMtxAuthClient：media Mtx Auth Client远程通信客户端。
        using var mediaMtxAuthClient = factory.CreateClient();
        // remoteMediaMtxAuthClient：remote Media Mtx Auth Client远程通信客户端。
        using var remoteMediaMtxAuthClient = factory.CreateClient();
        remoteMediaMtxAuthClient.BaseAddress = new Uri("https://localhost");
        // mediaMtxAuthPath：media Mtx Auth Path文件或目录路径。
        var mediaMtxAuthPath = "/internal/mediamtx/auth";
        // mediaMtxAuthBody：保存media Mtx Auth Body值。
        var mediaMtxAuthBody = new
        {
            action = "read",
            path = $"room-{roomId:N}",
            protocol = "webrtc"
        };
        // tokenMediaMtxAuth：保存token Media Mtx Auth值。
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
        // tokenWrongRoomAuth：保存token Wrong Room Auth值。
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
        // insecureRemoteMediaMtxAuth：保存insecure Remote Media Mtx Auth值。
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
        // 非回环且未启用 HTTPS 的远程请求即使声明管理动作也必须拒绝。
        using var insecureManagementAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new { action = "api" });
        Assert.Equal(HttpStatusCode.Unauthorized, insecureManagementAuth.StatusCode);

        mediaMtxAuthClient.DefaultRequestHeaders.Add("X-Test-MediaMtx-Loopback", "true");
        // 管理接口动作仅在本机回环或受信任 HTTPS 远程回调时放行。
        foreach (var managementAction in new[] { "api", "metrics", "pprof" })
        {
            using var managementAuth = await mediaMtxAuthClient.PostAsJsonAsync(
                mediaMtxAuthPath,
                new { action = managementAction });
            Assert.Equal(HttpStatusCode.OK, managementAuth.StatusCode);
        }
        // 未列入放行范围的动作仍需完整播放鉴权，缺少读取路径时返回 401。
        using var unsupportedActionAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new { action = "publish", path = $"room-{roomId:N}", protocol = "rtsp" });
        Assert.Equal(HttpStatusCode.Unauthorized, unsupportedActionAuth.StatusCode);
        // 独立录像路径通过本机回环 RTSP 读取预览路径，必须携带服务端签发的教室绑定中转令牌。
        using var localRtspRelayWithoutToken = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new { action = "read", path = $"room-{roomId:N}", protocol = "rtsp", ip = "127.0.0.1" });
        Assert.Equal(HttpStatusCode.Unauthorized, localRtspRelayWithoutToken.StatusCode);
        using var localRtspRelayAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new
            {
                action = "read",
                path = $"room-{roomId:N}",
                protocol = "rtsp",
                ip = "127.0.0.1",
                query = $"roomControlRelayToken={Uri.EscapeDataString(relayToken)}"
            });
        Assert.Equal(HttpStatusCode.OK, localRtspRelayAuth.StatusCode);
        // 非回环来源的 RTSP 读取仍被拒绝，不能借录像中转规则绕过播放鉴权。
        using var remoteRtspRelayAuth = await mediaMtxAuthClient.PostAsJsonAsync(
            mediaMtxAuthPath,
            new { action = "read", path = $"room-{roomId:N}", protocol = "rtsp", ip = "203.0.113.50" });
        Assert.Equal(HttpStatusCode.Unauthorized, remoteRtspRelayAuth.StatusCode);
        // viewerMediaMtxAuth：保存viewer Media Mtx Auth值。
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
        // operatorMediaMtxAuth：保存operator Media Mtx Auth值。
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
        // invalidPathMediaMtxAuth：保存invalid Path Media Mtx Auth值。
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

        // defaultExport：保存default Export值。
        var defaultExport = await client.GetStringAsync("/api/config/export");
        Assert.Null(ReadCameraPassword(defaultExport, roomName));

        // secretExport：保存secret Export值。
        var secretExport = await client.GetStringAsync("/api/config/export?includeSecrets=true");
        Assert.Equal("Camera#2024", ReadCameraPassword(secretExport, roomName));

        // contextFactory：保存context Factory值。
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync();
        // stored：保存stored值。
        var stored = await db.Rooms.AsNoTracking()
            .Where(item => item.Id == roomId)
            .Select(item => item.CameraPassword)
            .SingleAsync();
        Assert.StartsWith("dp:v1:", stored);
        Assert.DoesNotContain("Camera#2024", stored);
    }

    /// <summary>验证同源 WHEP 代理转发 SDP、隐藏上游地址并返回中文错误与会话关闭。</summary>
    [Fact]
    public async Task CameraWhepProxy_ProxiesSdpMapsChineseErrorsAndClosesSession()
    {
        using var client = await LoginAsync();
        var building = $"流媒体楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        var floor = await ReadSingleFloorAsync(client, building);
        var roomName = $"流媒体教室-{Guid.NewGuid():N}";
        using var roomResponse = JsonDocument.Parse(await (await client.PostAsJsonAsync(
            "/api/rooms",
            new { name = roomName, building, floor })).Content.ReadAsStringAsync());
        var roomId = roomResponse.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await client.PutAsJsonAsync(
                $"/api/rooms/{roomId}/camera",
                new { rtspUrl = "rtsp://192.168.1.64:554/Streaming/Channels/102", username = "camera-admin", password = "Camera#2024" }))
            .StatusCode);

        var previousStatus = factory.WhepStatus;
        var previousAnswer = factory.WhepAnswerSdp;
        var previousError = factory.WhepErrorBody;
        var previousLocation = factory.WhepLocation;
        try
        {
            var whepPath = $"/api/rooms/{roomId}/camera/whep";
            factory.WhepStatus = HttpStatusCode.Created;
            factory.WhepAnswerSdp = "v=0\r\ns=whep-answer";
            factory.WhepLocation = "http://mediamtx.test:8889/upstream-session";
            factory.MediaMtxRequests.Clear();
            using var success = await client.PostAsync(
                whepPath,
                new StringContent("v=0\r\no=offer", Encoding.UTF8, "application/sdp"));
            Assert.Equal(HttpStatusCode.Created, success.StatusCode);
            Assert.Equal("application/sdp", success.Content.Headers.ContentType?.MediaType);
            Assert.Equal("v=0\r\ns=whep-answer", await success.Content.ReadAsStringAsync());
            var location = success.Headers.Location?.ToString();
            Assert.NotNull(location);
            Assert.StartsWith($"/api/rooms/{roomId}/camera/whep/", location);
            Assert.DoesNotContain("roomControlToken", location);
            Assert.DoesNotContain("mediamtx.test", location);

            (string Method, string Url, string? Body)[] sent;
            lock (factory.MediaMtxRequests)
            {
                sent = [.. factory.MediaMtxRequests];
            }
            var post = Assert.Single(sent);
            Assert.Equal("POST", post.Method);
            Assert.Contains($"/room-{roomId:N}/whep?roomControlToken=", post.Url);
            Assert.Equal("v=0\r\no=offer", post.Body);

            using var closed = await client.DeleteAsync(location);
            Assert.Equal(HttpStatusCode.NoContent, closed.StatusCode);
            lock (factory.MediaMtxRequests)
            {
                Assert.Contains(factory.MediaMtxRequests, item =>
                    item.Method == "DELETE" && item.Url == "http://mediamtx.test:8889/upstream-session");
            }
            using var closedAgain = await client.DeleteAsync(location);
            Assert.Equal(HttpStatusCode.NoContent, closedAgain.StatusCode);

            factory.WhepStatus = HttpStatusCode.Unauthorized;
            factory.WhepErrorBody = "{\"status\":\"error\",\"error\":\"authentication error\"}";
            using var authFailed = await client.PostAsync(
                whepPath, new StringContent("v=0\r\no=bad", Encoding.UTF8, "application/sdp"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, authFailed.StatusCode);
            using (var error = JsonDocument.Parse(await authFailed.Content.ReadAsStringAsync()))
            {
                Assert.Equal("camera_auth_failed", error.RootElement.GetProperty("code").GetString());
                var message = error.RootElement.GetProperty("message").GetString()!;
                Assert.Contains("鉴权失败", message);
                Assert.DoesNotContain("authentication error", message);
                Assert.True(error.RootElement.GetProperty("retryable").GetBoolean());
            }

            factory.WhepStatus = HttpStatusCode.GatewayTimeout;
            factory.WhepErrorBody = "connection timed out";
            using var timedOut = await client.PostAsync(
                whepPath, new StringContent("v=0\r\no=slow", Encoding.UTF8, "application/sdp"));
            Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
            using (var error = JsonDocument.Parse(await timedOut.Content.ReadAsStringAsync()))
            {
                Assert.Equal("camera_stream_timeout", error.RootElement.GetProperty("code").GetString());
                Assert.Contains("超时", error.RootElement.GetProperty("message").GetString()!);
            }

            using var invalidOffer = await client.PostAsync(
                whepPath, new StringContent("not-sdp", Encoding.UTF8, "application/sdp"));
            Assert.Equal(HttpStatusCode.BadRequest, invalidOffer.StatusCode);
            using (var error = JsonDocument.Parse(await invalidOffer.Content.ReadAsStringAsync()))
            {
                Assert.Equal("invalid_offer", error.RootElement.GetProperty("code").GetString());
                Assert.Contains("播放请求无效", error.RootElement.GetProperty("message").GetString()!);
            }

            using var anonymous = factory.CreateClient();
            using var unauthorized = await anonymous.PostAsync(
                whepPath, new StringContent("v=0\r\no=offer", Encoding.UTF8, "application/sdp"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }
        finally
        {
            factory.WhepStatus = previousStatus;
            factory.WhepAnswerSdp = previousAnswer;
            factory.WhepErrorBody = previousError;
            factory.WhepLocation = previousLocation;
            factory.MediaMtxRequests.Clear();
        }
    }

    /// <summary>执行Camera Config_Preserves Dahua Stream Parameters的具体处理。</summary>
    [Fact]
    public async Task CameraConfig_PreservesDahuaStreamParameters()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"摄像头楼-{Guid.NewGuid():N}";
        await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 });
        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // roomResponse：保存响应结果。
        var roomResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "大华教室", building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);
        // roomDocument：保存room Document值。
        using var roomDocument = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        // roomId：当前教室的唯一标识。
        var roomId = roomDocument.RootElement.GetProperty("id").GetGuid();
        const string url = "rtsp://192.168.1.64:554/cam/realmonitor?channel=2&subtype=1";

        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera",
            new { rtspUrl = url, username = "camera-admin", password = "Camera#2024" });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        // rooms：保存rooms值。
        using var rooms = JsonDocument.Parse(await client.GetStringAsync("/api/rooms"));
        // camera：保存camera值。
        var camera = rooms.RootElement.EnumerateArray()
            .Single(room => room.GetProperty("id").GetGuid() == roomId)
            .GetProperty("camera");
        Assert.Equal(url, camera.GetProperty("cameraRtspUrl").GetString());
    }

    /// <summary>验证一个教室可添加多路摄像头并按摄像头维度播放与删除。</summary>
    [Fact]
    public async Task Cameras_SupportMultiplePerRoomAndScopedPlayback()
    {
        using var client = await LoginAsync();
        var building = $"多摄像头楼-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        var floor = await ReadSingleFloorAsync(client, building);
        using var roomResponse = JsonDocument.Parse(await (await client.PostAsJsonAsync(
            "/api/rooms", new { name = "多摄教室", building, floor })).Content.ReadAsStringAsync());
        var roomId = roomResponse.RootElement.GetProperty("id").GetGuid();

        // 第一路摄像头
        using var createFirst = await client.PostAsJsonAsync($"/api/rooms/{roomId}/cameras", new
        {
            name = "讲台",
            rtspUrl = "rtsp://192.168.1.64:554/Streaming/Channels/102",
            username = "admin",
            password = "Camera#2024"
        });
        Assert.Equal(HttpStatusCode.Created, createFirst.StatusCode);
        using var firstJson = JsonDocument.Parse(await createFirst.Content.ReadAsStringAsync());
        var firstId = firstJson.RootElement.GetProperty("id").GetGuid();

        // 第二路摄像头
        using var createSecond = await client.PostAsJsonAsync($"/api/rooms/{roomId}/cameras", new
        {
            name = "学生区",
            rtspUrl = "rtsp://192.168.1.65:554/Streaming/Channels/102",
            username = "admin",
            password = "Camera#2024"
        });
        Assert.Equal(HttpStatusCode.Created, createSecond.StatusCode);
        using var secondJson = JsonDocument.Parse(await createSecond.Content.ReadAsStringAsync());
        var secondId = secondJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal($"/api/rooms/{roomId}/cameras/{secondId}/whep",
            secondJson.RootElement.GetProperty("cameraWebRtcUrl").GetString());

        // 重名校验
        using var duplicate = await client.PostAsJsonAsync($"/api/rooms/{roomId}/cameras", new
        {
            name = "讲台",
            rtspUrl = "rtsp://192.168.1.66:554/stream"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // 列表按名称与排序返回全部摄像头，旧版 camera 字段保留首个
        using (var rooms = JsonDocument.Parse(await client.GetStringAsync("/api/rooms")))
        {
            var roomJson = rooms.RootElement.EnumerateArray()
                .Single(room => room.GetProperty("id").GetGuid() == roomId);
            Assert.Equal(2, roomJson.GetProperty("cameras").GetArrayLength());
            Assert.Equal("讲台", roomJson.GetProperty("camera").GetProperty("name").GetString());
        }

        // 第二路摄像头 WHEP 使用带摄像头 ID 的 MediaMTX 路径
        var previousStatus = factory.WhepStatus;
        var previousLocation = factory.WhepLocation;
        try
        {
            factory.WhepStatus = HttpStatusCode.Created;
            factory.WhepLocation = "http://mediamtx.test:8889/camera-session";
            lock (factory.MediaMtxRequests) factory.MediaMtxRequests.Clear();
            using var whep = await client.PostAsync(
                $"/api/rooms/{roomId}/cameras/{secondId}/whep",
                new StringContent("v=0\r\no=offer", Encoding.UTF8, "application/sdp"));
            Assert.Equal(HttpStatusCode.Created, whep.StatusCode);
            Assert.StartsWith($"/api/rooms/{roomId}/cameras/{secondId}/whep/", whep.Headers.Location?.ToString());
            lock (factory.MediaMtxRequests)
            {
                Assert.Contains(factory.MediaMtxRequests, item =>
                    item.Method == "POST" &&
                    item.Url.Contains($"/room-{roomId:N}-camera-{secondId:N}/whep?roomControlToken="));
            }
        }
        finally
        {
            factory.WhepStatus = previousStatus;
            factory.WhepLocation = previousLocation;
            lock (factory.MediaMtxRequests) factory.MediaMtxRequests.Clear();
        }

        // 更新第二路摄像头名称后列表反映新名称，删除后只剩一路
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/cameras/{secondId}",
            new { name = "后排", rtspUrl = "rtsp://192.168.1.65:554/Streaming/Channels/102", username = "admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/rooms/{roomId}/cameras/{firstId}")).StatusCode);
        using var afterDelete = JsonDocument.Parse(await client.GetStringAsync("/api/rooms"));
        var remaining = afterDelete.RootElement.EnumerateArray()
            .Single(room => room.GetProperty("id").GetGuid() == roomId)
            .GetProperty("cameras");
        Assert.Equal(1, remaining.GetArrayLength());
        Assert.Equal("后排", remaining[0].GetProperty("name").GetString());
    }

    /// <summary>打开Api Document_Requires Admin And Lists Endpoints。</summary>
    [Fact]
    public async Task OpenApiDocument_RequiresAdminAndListsEndpoints()
    {
        // anonymous：保存anonymous值。
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/openapi/v1.json")).StatusCode);

        // admin：保存admin值。
        using var admin = await LoginAsync();
        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await admin.GetAsync("/api/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/api/rooms", await response.Content.ReadAsStringAsync());
    }

    /// <summary>执行Health Endpoints_Report Liveness And Database Readiness的具体处理。</summary>
    [Fact]
    public async Task HealthEndpoints_ReportLivenessAndDatabaseReadiness()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();

        // live：保存live值。
        var live = await client.GetAsync("/health/live");
        // ready：保存ready值。
        var ready = await client.GetAsync("/health/ready");
        // legacy：保存legacy值。
        var legacy = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Contains("\"disk\":\"ok\"", await ready.Content.ReadAsStringAsync());
    }

    /// <summary>执行Request Id_Is Generated Or Echoed的具体处理。</summary>
    [Fact]
    public async Task RequestId_IsGeneratedOrEchoed()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();

        // generated：保存generated值。
        var generated = await client.GetAsync("/health/live");
        Assert.True(generated.Headers.TryGetValues("X-Request-Id", out var generatedValues));
        Assert.False(string.IsNullOrWhiteSpace(generatedValues!.Single()));

        // request：新创建的 当前请求或待发送请求。
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("X-Request-Id", "client-request-1");
        // echoed：保存echoed值。
        var echoed = await client.SendAsync(request);
        Assert.Equal("client-request-1", echoed.Headers.GetValues("X-Request-Id").Single());
    }

    /// <summary>执行Audit Logs_Require Operator Role的具体处理。</summary>
    [Fact]
    public async Task AuditLogs_RequireOperatorRole()
    {
        // admin：保存admin值。
        using var admin = await LoginAsync();

        // viewerName：保存名称。
        var viewerName = $"log-viewer-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync(
                "/api/users",
                new { username = viewerName, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        // operatorName：保存名称。
        var operatorName = $"log-operator-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync(
                "/api/users",
                new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);

        // viewer：保存viewer值。
        using var viewer = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await viewer.PostAsJsonAsync("/api/auth/login", new { username = viewerName, password = "viewer-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/logs/days?from=2026-01-01&to=2026-12-31")).StatusCode);

        // operatorClient：operator Client远程通信客户端。
        using var operatorClient = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await operatorClient.PostAsJsonAsync("/api/auth/login", new { username = operatorName, password = "operator-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/logs?limit=10")).StatusCode);
    }

    /// <summary>执行Camera Recordings_Require Operator Or Admin的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_RequireOperatorOrAdmin()
    {
        // admin：保存admin值。
        using var admin = await LoginAsync();
        // viewerName：保存名称。
        var viewerName = $"record-viewer-{Guid.NewGuid():N}";
        // operatorName：保存名称。
        var operatorName = $"record-operator-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
            new { username = viewerName, password = "viewer-pass", role = "viewer", isActive = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
            new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        // viewer：保存viewer值。
        using var viewer = factory.CreateClient();
        // operatorClient：operator Client远程通信客户端。
        using var operatorClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsJsonAsync("/api/auth/login",
            new { username = viewerName, password = "viewer-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await operatorClient.PostAsJsonAsync("/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);

        // roomId：当前教室的唯一标识。
        var roomId = Guid.NewGuid();
        // recordingId：recording Id唯一标识。
        var recordingId = Guid.NewGuid();
        // segmentId：segment Id唯一标识。
        var segmentId = Guid.NewGuid();
        // url：解析后的完整资源地址。
        var url = $"/api/rooms/{roomId}/camera/recordings";
        // anonymous：保存anonymous值。
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/camera/recordings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await operatorClient.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/camera/recording-rooms")).StatusCode);
        // activeRoom：保存active Room值。
        var activeRoom = new Room { Name = $"录像中-{Guid.NewGuid():N}" };
        // finishedRoom：保存finished Room值。
        var finishedRoom = new Room { Name = $"录像结束-{Guid.NewGuid():N}" };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            db.Rooms.AddRange(activeRoom, finishedRoom);
            await db.SaveChangesAsync();
        }
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            db.CameraRecordings.AddRange(
                new CameraRecording
                {
                    RoomId = activeRoom.Id,
                    Actor = "admin",
                    DirectoryName = $"test-{activeRoom.Id:N}",
                    Status = CameraRecordingStatus.Recording,
                    StartedAtUtc = DateTimeOffset.UtcNow
                },
                new CameraRecording
                {
                    RoomId = finishedRoom.Id,
                    Actor = "admin",
                    DirectoryName = $"test-{finishedRoom.Id:N}",
                    Status = CameraRecordingStatus.Completed,
                    StartedAtUtc = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
        }
        // activeRooms：保存active Rooms值。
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

        // 清理未结束的录像，避免后续对账用例扫描到本用例遗留的活动录像。
        await using var cleanup = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        await cleanup.CameraRecordings
            .Where(item => item.RoomId == activeRoom.Id || item.RoomId == finishedRoom.Id)
            .ExecuteDeleteAsync();
    }

    /// <summary>执行Camera Recordings_Legacy Cookie Gets User Id And Mismatched Id Is Rejected的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_LegacyCookieGetsUserIdAndMismatchedIdIsRejected()
    {
        // admin：保存admin值。
        using var admin = await LoginAsync();
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        // user：保存user值。
        var user = await db.Users.AsNoTracking().SingleAsync(item => item.Username == "admin");
        // options：方法或连接使用的配置选项。
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        string Ticket(Guid? userId)
        {
            // claims：保存claims值。
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, user.Username),
                new(ClaimTypes.Role, "admin"),
                new(UserService.SecurityStampClaimType, user.SecurityStamp)
            };
            if (userId.HasValue)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
            // identity：保存identity值。
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            return options.TicketDataFormat.Protect(new AuthenticationTicket(
                new ClaimsPrincipal(identity),
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10) },
                CookieAuthenticationDefaults.AuthenticationScheme));
        }

        // client：远程通信客户端。
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        // oldCookie：保存old Cookie值。
        using var oldCookie = new HttpRequestMessage(HttpMethod.Get, $"/api/camera/recordings?roomId={Guid.NewGuid()}");
        oldCookie.Headers.Add("Cookie", $"{options.Cookie.Name}={Ticket(null)}");
        // oldResponse：保存响应结果。
        using var oldResponse = await client.SendAsync(oldCookie);
        Assert.Equal(HttpStatusCode.OK, oldResponse.StatusCode);

        // wrongCookie：保存wrong Cookie值。
        using var wrongCookie = new HttpRequestMessage(HttpMethod.Get, "/api/camera/recordings/trash");
        wrongCookie.Headers.Add("Cookie", $"{options.Cookie.Name}={Ticket(Guid.NewGuid())}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrongCookie)).StatusCode);
    }

    /// <summary>执行Camera Recordings_Operators Can Delete Own And Restore Only What They Deleted的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_OperatorsCanDeleteOwnAndRestoreOnlyWhatTheyDeleted()
    {
        // admin：保存admin值。
        using var admin = await LoginAsync();
        // operatorName：保存名称。
        var operatorName = $"rec-op-{Guid.NewGuid():N}";
        // otherName：保存名称。
        var otherName = $"rec-other-{Guid.NewGuid():N}";
        // name：当前循环迭代出的元素。
        foreach (var name in new[] { operatorName, otherName })
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
                new { username = name, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        // op：保存op值。
        using var op = factory.CreateClient();
        // other：保存other值。
        using var other = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await op.PostAsJsonAsync("/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await other.PostAsJsonAsync("/api/auth/login",
            new { username = otherName, password = "operator-pass" })).StatusCode);

        // room：新创建的 当前关联的教室。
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
        // url：解析后的完整资源地址。
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync($"{url}/start", null)).StatusCode);
        // own：保存own值。
        CameraRecording own;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
            own = await db.CameraRecordings.AsNoTracking().SingleAsync(recording => recording.RoomId == room.Id);
        Assert.Equal(operatorId, own.OwnerUserId);
        await File.WriteAllBytesAsync(Path.Combine(factory.RecordingDirectory, own.DirectoryName, "own.mp4"), [1, 2]);
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync($"{url}/stop", null)).StatusCode);

        // ownSegment：保存own Segment值。
        CameraRecordingSegment ownSegment;
        // records：保存records值。
        var records = new[]
        {
            new CameraRecording { RoomId = room.Id, Actor = "admin", OwnerUserId = adminId, DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed },
            new CameraRecording { RoomId = room.Id, Actor = otherName, OwnerUserId = otherId, DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed },
            new CameraRecording { RoomId = room.Id, Actor = operatorName, DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed },
            new CameraRecording { RoomId = room.Id, Actor = operatorName, OwnerUserId = Guid.NewGuid(), DirectoryName = Guid.NewGuid().ToString("N"), StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed }
        };
        // segments：待处理或已查询的录像片段集合。
        var segments = records.Select(record => new CameraRecordingSegment
        {
            RecordingId = record.Id,
            FileName = "file.mp4",
            SizeBytes = 1
        }).ToArray();
        // record：当前循环迭代出的元素。
        foreach (var record in records)
        {
            // directory：本次使用的目录。
            var directory = Path.Combine(factory.RecordingDirectory, record.DirectoryName);
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, "file.mp4"), [3]);
        }
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            ownSegment = await db.CameraRecordingSegments.AsNoTracking().SingleAsync(segment => segment.RecordingId == own.Id);
            db.CameraRecordings.AddRange(records);
            db.CameraRecordingSegments.AddRange(segments);
            await db.SaveChangesAsync();
        }

        // list：按结果顺序保存的列表。
        var list = (await op.GetFromJsonAsync<JsonElement[]>($"/api/camera/recordings?roomId={room.Id}"))!;
        bool CanDelete(Guid id) => list.Single(item => item.GetProperty("recording").GetProperty("id").GetGuid() == id)
            .GetProperty("canDelete").GetBoolean();
        Assert.True(CanDelete(own.Id));
        Assert.All(records, record => Assert.False(CanDelete(record.Id)));
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync($"{url}/{records[0].Id}/{segments[0].Id}")).StatusCode);
        // i：循环使用的局部状态或迭代变量。
        for (var i = 0; i < records.Length; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync($"{url}/{records[i].Id}/{segments[i].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync($"{url}/{own.Id}")).StatusCode);

        // adminList：保存admin List值。
        var adminList = (await admin.GetFromJsonAsync<JsonElement[]>($"/api/camera/recordings?roomId={room.Id}"))!;
        Assert.True(adminList.Single(item => item.GetProperty("recording").GetProperty("id").GetGuid() == records[2].Id)
            .GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{url}/{records[2].Id}/{segments[2].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{url}/{records[1].Id}/{segments[1].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
        // trash：保存trash值。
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
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
            Assert.Equal(operatorId, (await db.CameraRecordings.AsNoTracking().SingleAsync(recording => recording.Id == own.Id)).OwnerUserId);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"{url}/{own.Id}/{ownSegment.Id}")).StatusCode);
    }

    /// <summary>执行Camera Recordings_List Filters By Building Floor And Room的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_ListFiltersByBuildingFloorAndRoom()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"录像筛选-{Guid.NewGuid():N}";
        // otherBuilding：保存other Building值。
        var otherBuilding = $"其他楼-{Guid.NewGuid():N}";
        // rooms：保存rooms值。
        Room[] rooms =
        [
            new() { Name = "101", Building = building, Floor = "一楼" },
            new() { Name = "102", Building = building, Floor = "一楼" },
            new() { Name = "201", Building = building, Floor = "二楼" },
            new() { Name = "101", Building = otherBuilding, Floor = "一楼" }
        ];
        // recordings：本次查询到的录像集合。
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
            await db.SaveChangesAsync();
        }
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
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
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await client.GetAsync($"/api/camera/recordings{query}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // json：解析出的 JSON 文档或片段。
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        // ids：保存ids值。
        var ids = rooms.Select(room => room.Id).ToHashSet();
        // all：保存all值。
        var all = await ReadItems("");
        // ours：保存ours值。
        var ours = all.Where(item => ids.Contains(item.GetProperty("roomId").GetGuid())).ToArray();
        Assert.Equal(rooms.Reverse().Select(room => room.Id),
            ours.Select(item => item.GetProperty("roomId").GetGuid()));
        // first：保存first值。
        var first = ours.Single(item => item.GetProperty("roomId").GetGuid() == rooms[0].Id);
        Assert.Equal(building, first.GetProperty("building").GetString());
        Assert.Equal("一楼", first.GetProperty("floor").GetString());
        Assert.Equal("101", first.GetProperty("roomName").GetString());
        Assert.Equal("片段.mp4", first.GetProperty("recording").GetProperty("segments")[0].GetProperty("fileName").GetString());

        // buildingQuery：保存building Query值。
        var buildingQuery = $"?building={Uri.EscapeDataString(building)}";
        Assert.Equal(3, (await ReadItems(buildingQuery)).Length);
        // floorQuery：保存floor Query值。
        var floorQuery = $"{buildingQuery}&floor={Uri.EscapeDataString("一楼")}";
        Assert.Equal(2, (await ReadItems(floorQuery)).Length);
        // roomItems：保存room Items值。
        var roomItems = await ReadItems($"{floorQuery}&roomId={rooms[0].Id}");
        Assert.Equal(rooms[0].Id, Assert.Single(roomItems).GetProperty("roomId").GetGuid());
        Assert.Empty(await ReadItems($"{floorQuery}&roomId={rooms[2].Id}"));

        // start：保存start值。
        var start = Uri.EscapeDataString("2020-01-01T08:00:00+08:00");
        // end：保存end值。
        var end = Uri.EscapeDataString("2020-01-02T08:00:00+08:00");
        // dateItems：保存date Items值。
        var dateItems = await ReadItems($"{floorQuery}&startUtc={start}&endUtc={end}");
        Assert.Equal(rooms[0].Id, Assert.Single(dateItems).GetProperty("roomId").GetGuid());
        Assert.Empty(await ReadItems($"{floorQuery}&roomId={rooms[1].Id}&startUtc={start}&endUtc={end}"));
        Assert.Equal(2, (await ReadItems($"{buildingQuery}&startUtc={end}")).Length);
        Assert.Single(await ReadItems($"{buildingQuery}&endUtc={end}"));
        // invalidDate：保存invalid Date值。
        using var invalidDate = await client.GetAsync($"/api/camera/recordings{buildingQuery}&startUtc={end}&endUtc={end}");
        Assert.Equal(HttpStatusCode.BadRequest, invalidDate.StatusCode);
    }

    /// <summary>执行Camera Recordings_Configured Root Preserves Existing And Active Recordings的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_ConfiguredRootPreservesExistingAndActiveRecordings()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/recording-storage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PutAsJsonAsync("/api/recording-storage", new { recordingRoot = "relative" })).StatusCode);
        // configuration：保存configuration值。
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        // configuredRoot：保存根目录。
        var configuredRoot = configuration["Camera:RecordingRoot"];
        // recordingStorageRoot：保存根目录。
        var recordingStorageRoot = configuration["RecordingStorage:Root"];
        Assert.Equal(factory.RecordingDirectory, configuredRoot);

        // building：保存building值。
        var building = $"录像目录-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // roomResponse：保存响应结果。
        using var roomResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "301", building, floor });
        // roomJson：保存room Json值。
        using var roomJson = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        // roomId：当前教室的唯一标识。
        var roomId = roomJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera", new { rtspUrl = "rtsp://192.168.1.64:554/stream" })).StatusCode);
        // recordingUrl：recording Url资源地址。
        var recordingUrl = $"/api/rooms/{roomId}/camera/recordings";
        // newRoot：保存根目录。
        var newRoot = Path.Combine(Path.GetDirectoryName(factory.RecordingDirectory)!, $"recordings-{Guid.NewGuid():N}");
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{recordingUrl}/start", null)).StatusCode);
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                .CreateDbContextAsync();
            // oldRecording：保存old Recording值。
            var oldRecording = await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == roomId);
            Assert.Equal(factory.RecordingDirectory, oldRecording.StorageRoot);
            // oldDirectory：保存old Directory值。
            var oldDirectory = Path.Combine(oldRecording.StorageRoot!, oldRecording.DirectoryName);
            await File.WriteAllBytesAsync(Path.Combine(oldDirectory, "old.mp4"), [1, 2, 3]);

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{recordingUrl}/stop", null)).StatusCode);
            // oldSegment：保存old Segment值。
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
            // nextRecording：保存next Recording值。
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

    /// <summary>执行Camera Recordings_Stop Lists And Downloads New And Legacy Files的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_StopListsAndDownloadsNewAndLegacyFiles()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"录像楼-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // roomResponse：保存响应结果。
        using var roomResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "301", building, floor });
        Assert.Equal(HttpStatusCode.Created, roomResponse.StatusCode);
        // roomJson：保存room Json值。
        using var roomJson = JsonDocument.Parse(await roomResponse.Content.ReadAsStringAsync());
        // roomId：当前教室的唯一标识。
        var roomId = roomJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/camera", new { rtspUrl = "rtsp://192.168.1.64:554/stream" })).StatusCode);
        // url：解析后的完整资源地址。
        var url = $"/api/rooms/{roomId}/camera/recordings";
        async Task<Guid[]> RecordingRooms() =>
            (await client.GetFromJsonAsync<Guid[]>("/api/camera/recording-rooms"))!;
        Assert.DoesNotContain(roomId, await RecordingRooms());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
        Assert.Contains(roomId, await RecordingRooms());

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        // recording：异步操作返回的 当前录像对象。
        var recording = await db.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == roomId);
        // directory：本次使用的目录。
        var directory = Path.Combine(factory.RecordingDirectory, recording.DirectoryName);
        // newFileName：保存名称。
        var newFileName = $"{building}_{floor}_301_2026-12-19_21-00-00-000000.mp4";
        // legacyDirectory：保存legacy Directory值。
        var legacyDirectory = Path.Combine(directory, $"room-{roomId:N}");
        Directory.CreateDirectory(legacyDirectory);
        var (recordingBytes, indexOffset, _, _) = RecordingPreviewTests.Recording();
        await File.WriteAllBytesAsync(Path.Combine(legacyDirectory, newFileName), recordingBytes);
        await File.WriteAllBytesAsync(Path.Combine(legacyDirectory, "2026-12-19_20-00-00-000000.mp4.mp4"), [4, 5]);

        // stopResponse：保存响应结果。
        using var stopResponse = await client.PostAsync($"{url}/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopResponse.StatusCode);
        Assert.DoesNotContain(roomId, await RecordingRooms());
        // result：本次操作产生的结果。
        using var result = JsonDocument.Parse(await stopResponse.Content.ReadAsStringAsync());
        Assert.False(result.RootElement.GetProperty("isRecording").GetBoolean());
        // segments：待处理或已查询的录像片段集合。
        var segments = result.RootElement.GetProperty("items")[0].GetProperty("segments").EnumerateArray().ToArray();
        Assert.Equal(2, segments.Length);
        // newSegment：保存new Segment值。
        var newSegment = segments.Single(segment => segment.GetProperty("fileName").GetString()!.EndsWith(newFileName));
        // oldSegment：保存old Segment值。
        var oldSegment = segments.Single(segment => segment.GetProperty("fileName").GetString()!.EndsWith(".mp4.mp4"));
        // expectedNewStart：保存expected New Start值。
        var expectedNewStart = RecordingSegmentTiming.ReadStart(newFileName, TimeZoneInfo.Local)!.Value;
        // expectedOldStart：保存expected Old Start值。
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
            // historicalResult：保存操作结果。
            using var historicalResult = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
            // historicalSegments：保存historical Segments值。
            var historicalSegments = historicalResult.RootElement.GetProperty("items")[0]
                .GetProperty("segments").EnumerateArray().ToArray();
            Assert.Equal(expectedNewStart, historicalSegments[0].GetProperty("startedAtUtc").GetDateTimeOffset());
            Assert.Equal(expectedNewStart.AddMilliseconds(200), historicalSegments[0].GetProperty("endedAtUtc").GetDateTimeOffset());
            Assert.Equal(expectedOldStart, historicalSegments[1].GetProperty("startedAtUtc").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, historicalSegments[1].GetProperty("endedAtUtc").ValueKind);
        }
        // newSegmentId：new Segment Id唯一标识。
        var newSegmentId = newSegment.GetProperty("id").GetGuid();
        await db.CameraRecordingSegments.Where(segment => segment.Id == newSegmentId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(segment => segment.StartedAtUtc, expectedNewStart)
                .SetProperty(segment => segment.EndedAtUtc, (DateTimeOffset?)null));
        using (var refreshed = await client.GetAsync(url))
        {
            // refreshedResult：保存操作结果。
            using var refreshedResult = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync());
            // refreshedSegment：保存refreshed Segment值。
            var refreshedSegment = refreshedResult.RootElement.GetProperty("items")[0]
                .GetProperty("segments")[0];
            Assert.Equal(expectedNewStart.AddMilliseconds(200), refreshedSegment.GetProperty("endedAtUtc").GetDateTimeOffset());
        }
        // segment：当前循环迭代出的元素。
        foreach (var segment in new[] { newSegment, oldSegment })
        {
            // segmentUrl：segment Url资源地址。
            var segmentUrl = $"{url}/{recording.Id}/{segment.GetProperty("id").GetGuid()}";
            // download：保存download值。
            using var download = await client.GetAsync(segmentUrl);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("video/mp4", download.Content.Headers.ContentType?.MediaType);
            if (segment.GetProperty("id").GetGuid() == newSegment.GetProperty("id").GetGuid())
            {
                Assert.Equal(newFileName, download.Content.Headers.ContentDisposition?.FileNameStar);
                Assert.Equal(recordingBytes, await download.Content.ReadAsByteArrayAsync());
                using var downloadRange = new HttpRequestMessage(HttpMethod.Get, segmentUrl);
                downloadRange.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
                using var partialDownload = await client.SendAsync(downloadRange);
                Assert.Equal(HttpStatusCode.PartialContent, partialDownload.StatusCode);
                Assert.Equal(recordingBytes[..2], await partialDownload.Content.ReadAsByteArrayAsync());
            }

            // preview：保存preview值。
            using var preview = await client.GetAsync($"{segmentUrl}?preview=true");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Equal("video/mp4", preview.Content.Headers.ContentType?.MediaType);
            Assert.Null(preview.Content.Headers.ContentDisposition);
            if (segment.GetProperty("id").GetGuid() == newSegment.GetProperty("id").GetGuid())
            {
                Assert.Equal(recordingBytes.Length + 64, preview.Content.Headers.ContentLength);
                // indexRequest：保存请求对象。
                using var indexRequest = new HttpRequestMessage(HttpMethod.Get, $"{segmentUrl}?preview=true");
                indexRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(indexOffset, indexOffset + 7);
                // indexResponse：保存响应结果。
                using var indexResponse = await client.SendAsync(indexRequest);
                Assert.Equal(HttpStatusCode.PartialContent, indexResponse.StatusCode);
                Assert.Equal(new byte[] { 0, 0, 0, 64, (byte)'s', (byte)'i', (byte)'d', (byte)'x' },
                    await indexResponse.Content.ReadAsByteArrayAsync());
            }

            // rangeRequest：保存请求对象。
            using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, $"{segmentUrl}?preview=true");
            rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
            // rangedPreview：保存ranged Preview值。
            using var rangedPreview = await client.SendAsync(rangeRequest);
            Assert.Equal(HttpStatusCode.PartialContent, rangedPreview.StatusCode);
            Assert.Equal(2, (await rangedPreview.Content.ReadAsByteArrayAsync()).Length);
        }

        // previewUrl：preview Url资源地址。
        var previewUrl = $"{url}/{recording.Id}/{newSegment.GetProperty("id").GetGuid()}?preview=true";
        // i：循环使用的局部状态或迭代变量。
        for (var i = 0; i < 550; i++)
        {
            // rangeRequest：保存请求对象。
            using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, previewUrl);
            rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await client.SendAsync(rangeRequest);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        }
        // session：保存session值。
        using var session = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
    }

    /// <summary>执行Camera Recordings_Delete Segment Preserves Other Files And Empty Session的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_DeleteSegmentPreservesOtherFilesAndEmptySession()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = $"片段删除-{Guid.NewGuid():N}" };
        // otherRoom：保存other Room值。
        var otherRoom = new Room { Name = $"其他教室-{Guid.NewGuid():N}" };
        // recording：新创建的 当前录像对象。
        var recording = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory,
            Status = CameraRecordingStatus.Completed,
            SizeBytes = 5
        };
        // otherRecording：保存other Recording值。
        var otherRecording = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory,
            Status = CameraRecordingStatus.Completed
        };
        // first：保存first值。
        var first = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "first.mp4", SizeBytes = 2 };
        // second：保存second值。
        var second = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "second.mp4", SizeBytes = 3 };
        // directory：本次使用的目录。
        var directory = Path.Combine(factory.RecordingDirectory, recording.DirectoryName);
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, first.FileName), [1, 2]);
        await File.WriteAllBytesAsync(Path.Combine(directory, second.FileName), [3, 4, 5]);
        await using (var setup = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            setup.Rooms.AddRange(room, otherRoom);
            await setup.SaveChangesAsync();
        }
        await using (var setup = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            setup.CameraRecordings.AddRange(recording, otherRecording);
            setup.CameraRecordingSegments.AddRange(first, second);
            await setup.SaveChangesAsync();
        }

        // url：解析后的完整资源地址。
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
        await using (var verify = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            // stored：保存stored值。
            var stored = await verify.CameraRecordings.AsNoTracking().Include(item => item.Segments)
                .SingleAsync(item => item.Id == recording.Id);
            Assert.Equal(3, stored.SizeBytes);
            Assert.Equal(second.Id, Assert.Single(stored.Segments).Id);
        }

        File.Delete(Path.Combine(directory, second.FileName));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}/{second.Id}")).StatusCode);
        await using (var verify = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            // stored：保存stored值。
            var stored = await verify.CameraRecordings.AsNoTracking().Include(item => item.Segments)
                .SingleAsync(item => item.Id == recording.Id);
            Assert.Equal(0, stored.SizeBytes);
            Assert.Empty(stored.Segments);
        }
        // untracked：保存untracked值。
        var untracked = Path.Combine(directory, "untracked.mp4");
        await File.WriteAllBytesAsync(untracked, [9]);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{url}?onlyIfEmpty=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(url)).StatusCode);
        Assert.True(File.Exists(untracked));
        File.Delete(untracked);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}?onlyIfEmpty=true")).StatusCode);
        Assert.True(Directory.Exists(directory));
        // final：保存final值。
        await using var final = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await final.CameraRecordings.AnyAsync(item => item.Id == recording.Id));
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsync($"/api/camera/recordings/trash/{first.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{url}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/camera/recordings/trash/{first.Id}")).StatusCode);
        Assert.False(File.Exists(Path.Combine(directory, first.FileName)));
    }

    /// <summary>执行Camera Recordings_Permanent Delete Preserves File Referenced By Another Session的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_PermanentDeletePreservesFileReferencedByAnotherSession()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = $"共享文件-{Guid.NewGuid():N}" };
        // directoryName：目录名称或相对目录路径。
        var directoryName = Guid.NewGuid().ToString("N");
        CameraRecording Recording(string name) => new()
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = name,
            StorageRoot = factory.RecordingDirectory,
            Status = CameraRecordingStatus.Completed
        };
        // first：保存first值。
        var first = Recording(directoryName);
        // second：保存second值。
        var second = Recording(OperatingSystem.IsWindows() ? directoryName.ToUpperInvariant() : directoryName);
        // deleted：保存deleted值。
        var deleted = new CameraRecordingSegment { RecordingId = first.Id, FileName = "video.mp4", SizeBytes = 1 };
        // retained：保存retained值。
        var retained = new CameraRecordingSegment { RecordingId = second.Id, FileName = "video.mp4", SizeBytes = 1 };
        // directory：本次使用的目录。
        var directory = Path.Combine(factory.RecordingDirectory, directoryName);
        Directory.CreateDirectory(directory);
        // path：文件或资源的完整路径。
        var path = Path.Combine(directory, "video.mp4");
        await File.WriteAllBytesAsync(path, [1]);
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using (var coreDb = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            coreDb.Rooms.Add(room);
            await coreDb.SaveChangesAsync();
        }
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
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

    /// <summary>执行Camera Recordings_Trash Settings Validate And Persist的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_TrashSettingsValidateAndPersist()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // service：本次调用的业务服务。
        var service = factory.Services.GetRequiredService<CameraRecordingService>();
        // original：保存original值。
        var original = await service.GetTrashRetentionDaysAsync(CancellationToken.None);
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 0 })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 3651 })).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await client.PutAsJsonAsync("/api/camera/recordings/trash/settings", new { retentionDays = 14 })).StatusCode);
            // response：异步操作返回的 远端或方法返回的响应对象。
            using var response = await client.GetAsync("/api/camera/recordings/trash/settings");
            // json：解析出的 JSON 文档或片段。
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(14, json.RootElement.GetProperty("retentionDays").GetInt32());
        }
        finally
        {
            await service.SetTrashRetentionDaysAsync(original, CancellationToken.None);
        }
    }

    /// <summary>执行Camera Recordings_Active Room Cannot Be Deleted的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_ActiveRoomCannotBeDeleted()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = $"录像中-{Guid.NewGuid():N}" };
        // recording：新创建的 当前录像对象。
        var recording = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = Guid.NewGuid().ToString("N"),
            Status = CameraRecordingStatus.Recording
        };
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        await using var mediaDb = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        mediaDb.CameraRecordings.Add(recording);
        await mediaDb.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/rooms/{room.Id}")).StatusCode);
        Assert.True(await db.Rooms.AnyAsync(item => item.Id == room.Id));
        Assert.True(await mediaDb.CameraRecordings.AnyAsync(item => item.Id == recording.Id));
        await mediaDb.CameraRecordings.Where(item => item.Id == recording.Id).ExecuteDeleteAsync();
    }

    /// <summary>执行Camera Recordings_Trash Survives Room Deletion And Expires Using Current Setting的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_TrashSurvivesRoomDeletionAndExpiresUsingCurrentSetting()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = $"回收站-{Guid.NewGuid():N}" };
        // recording：新创建的 当前录像对象。
        var recording = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory,
            Status = CameraRecordingStatus.Completed
        };
        // segment：新创建的 录像或时间段中的一个片段。
        var segment = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "video.mp4", SizeBytes = 2 };
        // directory：本次使用的目录。
        var directory = Path.Combine(factory.RecordingDirectory, recording.DirectoryName);
        Directory.CreateDirectory(directory);
        // path：文件或资源的完整路径。
        var path = Path.Combine(directory, segment.FileName);
        await File.WriteAllBytesAsync(path, [1, 2]);
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using (var coreDb = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            coreDb.Rooms.Add(room);
            await coreDb.SaveChangesAsync();
        }
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        db.CameraRecordings.Add(recording);
        db.CameraRecordingSegments.Add(segment);
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{room.Id}")).StatusCode);
        Assert.True(File.Exists(path));
        using (var trash = await client.GetAsync("/api/camera/recordings/trash"))
        {
            // json：解析出的 JSON 文档或片段。
            using var json = JsonDocument.Parse(await trash.Content.ReadAsStringAsync());
            // entry：集合或映射中的单个条目。
            var entry = json.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == segment.Id);
            Assert.False(entry.GetProperty("canRestore").GetBoolean());
        }
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsync($"/api/camera/recordings/trash/{segment.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/camera/recordings/trash/{segment.Id}")).StatusCode);
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/camera/recordings/trash/{segment.Id}"))
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal(new byte[] { 1 }, await response.Content.ReadAsByteArrayAsync());
        }

        // service：本次调用的业务服务。
        var service = factory.Services.GetRequiredService<CameraRecordingService>();
        // oldDays：保存old Days值。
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

    /// <summary>执行Camera Recordings_Delete Segment Rejects Active And Escaping Paths的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_DeleteSegmentRejectsActiveAndEscapingPaths()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = $"片段保护-{Guid.NewGuid():N}" };
        // active：保存active值。
        var active = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory,
            Status = CameraRecordingStatus.Recording
        };
        // completed：保存completed值。
        var completed = new CameraRecording
        {
            RoomId = room.Id,
            Actor = "admin",
            DirectoryName = Guid.NewGuid().ToString("N"),
            StorageRoot = factory.RecordingDirectory,
            Status = CameraRecordingStatus.Completed
        };
        // activeSegment：保存active Segment值。
        var activeSegment = new CameraRecordingSegment
        { RecordingId = active.Id, FileName = "active.mp4", SizeBytes = 1 };
        // externalName：保存名称。
        var externalName = $"{Guid.NewGuid():N}.mp4";
        // invalid：保存invalid值。
        var invalid = new CameraRecordingSegment
        { RecordingId = completed.Id, FileName = $"../{externalName}", SizeBytes = 1 };
        // externalPath：external Path文件或目录路径。
        var externalPath = Path.Combine(factory.RecordingDirectory, externalName);
        Directory.CreateDirectory(factory.RecordingDirectory);
        await File.WriteAllBytesAsync(externalPath, [1]);
        await using (var setup = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            setup.Rooms.Add(room);
            await setup.SaveChangesAsync();
        }
        await using (var setup = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            setup.CameraRecordings.AddRange(active, completed);
            setup.CameraRecordingSegments.AddRange(activeSegment, invalid);
            await setup.SaveChangesAsync();
        }

        // url：解析后的完整资源地址。
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{url}/{active.Id}/{activeSegment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError,
            (await client.DeleteAsync($"{url}/{completed.Id}/{invalid.Id}")).StatusCode);
        Assert.True(File.Exists(externalPath));
        // verify：保存verify值。
        await using var verify = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        Assert.True(await verify.CameraRecordingSegments.AnyAsync(item => item.Id == activeSegment.Id));
        Assert.True(await verify.CameraRecordingSegments.AnyAsync(item => item.Id == invalid.Id));

        // 清理活动录像，避免后续对账用例扫描到本用例遗留的活动录像。
        await verify.CameraRecordingSegments.Where(item => item.RecordingId == active.Id || item.RecordingId == completed.Id)
            .ExecuteDeleteAsync();
        await verify.CameraRecordings.Where(item => item.RoomId == room.Id).ExecuteDeleteAsync();
    }

    /// <summary>执行Camera Recordings_Stop Logs Segment Gap And Session的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_StopLogsSegmentGapAndSession()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = "录像日志", CameraRtspUrl = "rtsp://camera.example/live" };
        // services：保存services值。
        var services = factory.Services;
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        // url：解析后的完整资源地址。
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
        // recording：异步操作返回的 当前录像对象。
        await using var mediaDb = await services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        var recording = await mediaDb.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == room.Id);
        // directory：本次使用的目录。
        var directory = Path.Combine(recording.StorageRoot!, recording.DirectoryName);
        var (bytes, _, _, _) = RecordingPreviewTests.Recording();
        await File.WriteAllBytesAsync(Path.Combine(directory, "room_2026-12-20_15-58-00-000000.mp4"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(directory, "room_2026-12-20_15-58-05-000000.mp4"), bytes);
        // logger：保存logger值。
        var logger = new CaptureLogger<CameraRecordingService>();
        // service：新创建的 本次调用的业务服务。
        var service = new CameraRecordingService(
            services.GetRequiredService<IDbContextFactory<MediaDbContext>>(),
            services.GetRequiredService<IMediaRoomCatalog>(),
            services.GetRequiredService<MediaMtxClient>(),
            services.GetRequiredService<ICameraSecretProtector>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<IHostEnvironment>(),
            services.GetRequiredService<RecordingPreviewService>(),
            services.GetRequiredService<MediaOperationCoordinator>(),
            logger);

        await service.StopAsync(room.Id, new RecordingAccess(Guid.NewGuid(), true), CancellationToken.None);

        Assert.Equal(2, logger.Entries.Count(entry => entry.Message.Contains("Camera recording segment.")));
        // gap：保存gap值。
        var gap = Assert.Single(logger.Entries, entry => entry.Message.Contains("Possible camera recording gap"));
        Assert.Equal(room.Id, gap.Properties["RoomId"]);
        Assert.Equal(recording.Id, gap.Properties["RecordingId"]);
        Assert.Equal(4.8d, (double)gap.Properties["GapSeconds"]!, 3);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("Camera recording finished."));
    }

    /// <summary>执行Camera Recordings_Reconciles Missing Path Without Discarding Segments的具体处理。</summary>
    [Fact]
    public async Task CameraRecordings_ReconcilesMissingPathWithoutDiscardingSegments()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // room：新创建的 当前关联的教室。
        var room = new Room
        {
            Name = "录像对账",
            Building = "测试楼",
            Floor = "一楼",
            CameraRtspUrl = "rtsp://192.168.1.64:554/stream"
        };
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        // url：解析后的完整资源地址。
        var url = $"/api/rooms/{room.Id}/camera/recordings";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
        // recording：异步操作返回的 当前录像对象。
        await using var mediaDb = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        var recording = await mediaDb.CameraRecordings.AsNoTracking().SingleAsync(item => item.RoomId == room.Id);
        // directory：本次使用的目录。
        var directory = Path.Combine(recording.StorageRoot!, recording.DirectoryName);
        await File.WriteAllBytesAsync(Path.Combine(directory, "interrupted.mp4"), [1, 2, 3]);
        // service：本次调用的业务服务。
        var service = factory.Services.GetRequiredService<CameraRecordingService>();
        try
        {
            Assert.Equal(0, await service.ReconcileAsync(CancellationToken.None));
            factory.MediaMtxPathGetStatus = HttpStatusCode.ServiceUnavailable;
            await Assert.ThrowsAsync<CameraUnavailableException>(() => service.ReconcileAsync(CancellationToken.None));
            Assert.Equal(CameraRecordingStatus.Recording,
                (await mediaDb.CameraRecordings.AsNoTracking().SingleAsync(item => item.Id == recording.Id)).Status);

            factory.MediaMtxPathGetStatus = HttpStatusCode.NotFound;
            Assert.Equal(1, await service.ReconcileAsync(CancellationToken.None));
            // finished：保存finished值。
            var finished = await mediaDb.CameraRecordings.AsNoTracking()
                .Include(item => item.Segments).SingleAsync(item => item.Id == recording.Id);
            Assert.Equal(CameraRecordingStatus.Failed, finished.Status);
            Assert.NotNull(finished.EndedAtUtc);
            Assert.Equal(3, finished.SizeBytes);
            // segment：录像或时间段中的一个片段。
            var segment = Assert.Single(finished.Segments);
            Assert.Null(segment.EndedAtUtc);
            Assert.Equal(HttpStatusCode.OK,
                (await client.GetAsync($"{url}/{recording.Id}/{segment.Id}")).StatusCode);

            factory.MediaMtxPathGetStatus = null;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{url}/start", null)).StatusCode);
            factory.MediaMtxPathGetStatus = HttpStatusCode.ServiceUnavailable;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsync($"{url}/stop", null)).StatusCode);
            factory.MediaMtxPathGetStatus = HttpStatusCode.NotFound;
            // interruptedResponse：保存响应结果。
            using var interruptedResponse = await client.PostAsync($"{url}/stop", null);
            Assert.Equal(HttpStatusCode.OK, interruptedResponse.StatusCode);
            // interruptedJson：保存interrupted Json值。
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

    /// <summary>执行Room Version_Rejects Stale Update And Delete的具体处理。</summary>
    [Fact]
    public async Task RoomVersion_RejectsStaleUpdateAndDelete()
    {
        // client：异步操作返回的 远程通信客户端。
        using var client = await LoginAsync();
        // building：保存building值。
        var building = $"并发楼-{Guid.NewGuid():N}";
        Assert.Equal(
            HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/buildings", new { name = building, floorCount = 1 })).StatusCode);
        // floor：保存floor值。
        var floor = await ReadSingleFloorAsync(client, building);
        // roomName：保存名称。
        var roomName = $"并发教室-{Guid.NewGuid():N}";
        // created：保存created值。
        var created = await client.PostAsJsonAsync("/api/rooms", new { name = roomName, building, floor });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // 创建响应只返回公开字段，不暴露摄像头密文等实体列。
        var createdJson = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("cameraPassword", createdJson);
        // createdDocument：保存created Document值。
        using var createdDocument = JsonDocument.Parse(createdJson);
        // roomId：当前教室的唯一标识。
        var roomId = createdDocument.RootElement.GetProperty("id").GetGuid();
        // version：保存version值。
        var version = createdDocument.RootElement.GetProperty("version").GetInt32();

        // staleUpdate：保存stale Update值。
        var staleUpdate = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}",
            new { name = roomName, building, floor, version = version + 5 });
        Assert.Equal(HttpStatusCode.Conflict, staleUpdate.StatusCode);

        // update：保存update值。
        var update = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}",
            new { name = $"{roomName}-改", building, floor, version });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        // staleDelete：保存stale Delete值。
        var staleDelete = await client.DeleteAsync($"/api/rooms/{roomId}?version={version}");
        Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);

        // delete：保存delete值。
        var delete = await client.DeleteAsync($"/api/rooms/{roomId}?version={version + 1}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    /// <summary>执行Diagnostics Endpoint_Requires Admin And Returns Counters的具体处理。</summary>
    [Fact]
    public async Task DiagnosticsEndpoint_RequiresAdminAndReturnsCounters()
    {
        // anonymous：保存anonymous值。
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/diagnostics")).StatusCode);

        // admin：保存admin值。
        using var admin = await LoginAsync();
        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await admin.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // json：异步操作返回的 解析出的 JSON 文档或片段。
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"pulses\"", json);
        Assert.Contains("\"cameras\"", json);
        Assert.Contains("\"database\"", json);
        Assert.Contains("\"logDirectory\"", json);
    }

    /// <summary>执行System Status Endpoint_Requires Admin And Returns Module Versions的具体处理。</summary>
    [Fact]
    public async Task SystemStatusEndpoint_RequiresAdminAndReturnsModuleVersions()
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/system/status")).StatusCode);

        using var admin = await LoginAsync();
        using var response = await admin.GetAsync("/api/system/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var api = root.GetProperty("api");
        var apiVersion = api.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(apiVersion));
        Assert.True(api.GetProperty("uptimeSeconds").GetInt64() >= 0);
        Assert.False(string.IsNullOrWhiteSpace(api.GetProperty("logDirectory").GetString()));
        Assert.Equal("ok", root.GetProperty("database").GetProperty("status").GetString());
        var mediaDatabase = root.GetProperty("mediaDatabase");
        Assert.Equal("ok", mediaDatabase.GetProperty("status").GetString());
        Assert.True(mediaDatabase.TryGetProperty("sizeBytes", out _));
        Assert.True(mediaDatabase.TryGetProperty("freeDiskBytes", out _));
        Assert.Equal("InProcess", root.GetProperty("media").GetProperty("mode").GetString());
        Assert.Equal("ok", root.GetProperty("media").GetProperty("status").GetString());
        Assert.Equal(HostVersions.Media, root.GetProperty("media").GetProperty("version").GetString());
        Assert.Equal("InProcess", root.GetProperty("controllerGateway").GetProperty("mode").GetString());
        Assert.Equal("ok", root.GetProperty("controllerGateway").GetProperty("status").GetString());
        Assert.Equal(HostVersions.Gateway, root.GetProperty("controllerGateway").GetProperty("version").GetString());
        Assert.Equal("InProcess", root.GetProperty("realtime").GetProperty("mode").GetString());
        Assert.Equal("ok", root.GetProperty("realtime").GetProperty("status").GetString());
        Assert.Equal(HostVersions.Realtime, root.GetProperty("realtime").GetProperty("version").GetString());
        Assert.Equal("InProcess", root.GetProperty("scheduler").GetProperty("mode").GetString());
        Assert.Equal("ok", root.GetProperty("scheduler").GetProperty("status").GetString());
        Assert.Equal(HostVersions.Scheduler, root.GetProperty("scheduler").GetProperty("version").GetString());
        Assert.Equal("available", root.GetProperty("mediaMtx").GetProperty("status").GetString());
        Assert.Equal("v1.23.0", root.GetProperty("mediaMtx").GetProperty("version").GetString());
        Assert.True(root.GetProperty("controllers").TryGetProperty("online", out _));
        Assert.True(root.GetProperty("controllers").TryGetProperty("total", out _));
    }

    /// <summary>执行System Status Endpoint_When Media Mtx Fails_Reports Unavailable的具体处理。</summary>
    [Fact]
    public async Task SystemStatusEndpoint_WhenMediaMtxFails_ReportsUnavailable()
    {
        factory.MediaMtxHealthStatus = HttpStatusCode.ServiceUnavailable;
        try
        {
            using var admin = await LoginAsync();
            using var response = await admin.GetAsync("/api/system/status");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var mediaMtx = body.RootElement.GetProperty("mediaMtx");
            Assert.Equal("unavailable", mediaMtx.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, mediaMtx.GetProperty("version").ValueKind);
        }
        finally
        {
            factory.MediaMtxHealthStatus = HttpStatusCode.OK;
        }
    }

    /// <summary>状态页模块控制需要管理员权限并转发到托盘命令。</summary>
    [Fact]
    public async Task SystemModuleControlEndpoint_ApiRestart_SendsTrayCommandAndReturnsAccepted()
    {
        factory.TrayCommand.Commands.Clear();
        factory.TrayCommand.Response = "ok:API 服务正在重启。";
        factory.TrayCommand.Error = null;
        try
        {
            using var anonymous = factory.CreateClient();
            var anonymousResponse = await anonymous.PostAsJsonAsync(
                "/api/system/modules/api/control", new { action = "restart" });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

            using var admin = await LoginAsync();
            using var response = await admin.PostAsJsonAsync(
                "/api/system/modules/api/control", new { action = "restart" });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("api", body.RootElement.GetProperty("module").GetString());
            Assert.Equal("restart", body.RootElement.GetProperty("action").GetString());
            Assert.True(body.RootElement.GetProperty("pending").GetBoolean());
            Assert.Contains("module api restart", factory.TrayCommand.Commands);
        }
        finally
        {
            factory.TrayCommand.Response = "ok:操作已执行。";
            factory.TrayCommand.Error = null;
        }
    }

    /// <summary>模块控制拒绝未知模块、非法操作与进程内模块。</summary>
    [Fact]
    public async Task SystemModuleControlEndpoint_ValidatesModuleAndMode()
    {
        using var admin = await LoginAsync();

        using var unknownModule = await admin.PostAsJsonAsync(
            "/api/system/modules/unknown/control", new { action = "start" });
        Assert.Equal(HttpStatusCode.NotFound, unknownModule.StatusCode);

        using var invalidAction = await admin.PostAsJsonAsync(
            "/api/system/modules/api/control", new { action = "pause" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidAction.StatusCode);

        foreach (var moduleId in new[] { "media", "controller-gateway" })
        {
            using var response = await admin.PostAsJsonAsync(
                $"/api/system/modules/{moduleId}/control", new { action = "restart" });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains("进程内模式", body.RootElement.GetProperty("detail").GetString());
        }

        using var mediaMtx = await admin.PostAsJsonAsync(
            "/api/system/modules/mediamtx/control", new { action = "restart" });
        Assert.Equal(HttpStatusCode.Conflict, mediaMtx.StatusCode);
    }

    /// <summary>托盘返回失败时模块控制返回 503 并保留中文原因。</summary>
    [Fact]
    public async Task SystemModuleControlEndpoint_WhenTrayFails_ReturnsServiceUnavailable()
    {
        factory.TrayCommand.Commands.Clear();
        factory.TrayCommand.Response = "error:启动失败：端口被占用。";
        factory.TrayCommand.Error = null;
        try
        {
            using var admin = await LoginAsync();
            using var response = await admin.PostAsJsonAsync(
                "/api/system/modules/api/control", new { action = "restart" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains("端口被占用", body.RootElement.GetProperty("detail").GetString());
        }
        finally
        {
            factory.TrayCommand.Response = "ok:操作已执行。";
            factory.TrayCommand.Error = null;
        }
    }

    /// <summary>执行Backup Endpoints_Require Admin And Create Backup的具体处理。</summary>
    [Fact]
    public async Task BackupEndpoints_RequireAdminAndCreateBackup()
    {
        // anonymous：保存anonymous值。
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsync("/api/backups", content: null)).StatusCode);

        // admin：保存admin值。
        using var admin = await LoginAsync();
        // created：保存created值。
        var created = await admin.PostAsync("/api/backups", content: null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // json：异步操作返回的 解析出的 JSON 文档或片段。
        var json = await admin.GetStringAsync("/api/backups");
        Assert.Contains("roomcontrol-", json);
        Assert.Contains(".db", json);
    }

    /// <summary>执行Serilog_Writes Rolling Log File的具体处理。</summary>
    [Fact]
    public async Task Serilog_WritesRollingLogFile()
    {
        // client：远程通信客户端。
        using var client = factory.CreateClient();
        await client.GetAsync("/health/live");

        // files：保存files值。
        string[] files = Directory.Exists(factory.LogDirectory)
            ? Directory.GetFiles(factory.LogDirectory, "api-*.log")
            : [];
        Assert.NotEmpty(files);
    }

    /// <summary>超过绝对会话寿命的 Cookie 即使账号状态与安全戳仍有效也必须被拒绝。</summary>
    [Fact]
    public async Task Session_RejectsCookieBeyondAbsoluteLifetime()
    {
        using var admin = await LoginAsync();
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        var user = await db.Users.AsNoTracking().SingleAsync(item => item.Username == "admin");
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Role, "admin"),
            new(UserService.SecurityStampClaimType, user.SecurityStamp),
            new(UserService.SessionIssuedClaimType,
                DateTimeOffset.UtcNow.AddHours(-25).ToUnixTimeSeconds().ToString()),
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var cookie = options.TicketDataFormat.Protect(new AuthenticationTicket(
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10) },
            CookieAuthenticationDefaults.AuthenticationScheme));

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Add("Cookie", $"{options.Cookie.Name}={cookie}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    /// <summary>退出登录后，先前复制的会话 Cookie 必须立即失效。</summary>
    [Fact]
    public async Task Logout_RevokesPreviouslyIssuedSessionCookie()
    {
        using var loginClient = factory.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var login = await loginClient.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        var cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        using var stolenClient = factory.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false });
        using (var before = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            before.Headers.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.OK, (await stolenClient.SendAsync(before)).StatusCode);
        }

        using (var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            logout.Headers.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.NoContent, (await stolenClient.SendAsync(logout)).StatusCode);
        }

        using var after = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        after.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stolenClient.SendAsync(after)).StatusCode);
    }

    /// <summary>配置导出（即使是不含密钥的默认导出）也应写入操作审计日志。</summary>
    [Fact]
    public async Task ConfigExport_IsRecordedInAuditLogs()
    {
        using var admin = await LoginAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/config/export")).StatusCode);
        // 尾斜杠写法同样命中导出端点，审计也必须记录，并按是否包含明文凭据区分动作。
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/config/export/?includeSecrets=true")).StatusCode);

        var logs = await admin.GetStringAsync(
            $"/api/logs?limit=100&q={Uri.EscapeDataString("导出配置")}");
        Assert.Contains("导出配置", logs);
        Assert.Contains("含明文凭据", logs);
    }

    /// <summary>在测试数据库中直接创建一间空教室，供实时订阅与状态推送用例使用。</summary>
    /// <returns>新教室的主键。</returns>
    private async Task<Guid> CreateRoomAsync()
    {
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        await using var db = await contextFactory.CreateDbContextAsync();
        var room = new Room { Name = $"实时-{Guid.NewGuid():N}" };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    /// <summary>用指定账号密码登录后建立带 Cookie 与同源 Origin 的实时 WebSocket 连接。</summary>
    /// <param name="username">登录用户名。</param>
    /// <param name="password">登录密码。</param>
    /// <returns>已升级的 WebSocket 客户端。</returns>
    private async Task<WebSocket> ConnectControlSocketAsync(string username, string password)
    {
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        var cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var webSocketClient = factory.Server.CreateWebSocketClient();
        webSocketClient.ConfigureRequest = request =>
        {
            request.Headers.Cookie = cookie;
            request.Headers.Origin = "http://localhost";
            request.Headers["X-Forwarded-Proto"] = "ws";
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await webSocketClient.ConnectAsync(
            new Uri($"ws://localhost{RealtimeProtocol.Path}"),
            timeout.Token);
    }

    /// <summary>发送一条 JSON 文本 WebSocket 消息。</summary>
    private static Task SendJsonAsync(WebSocket socket, string json, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellationToken);

    /// <summary>接收并解析一条完整的 JSON 文本 WebSocket 消息。</summary>
    private static async Task<JsonDocument> ReceiveJsonAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, cancellationToken);
            payload.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return JsonDocument.Parse(payload.ToArray());
    }

    /// <summary>执行执行登录Login处理。</summary>
    private async Task<HttpClient> LoginAsync()
    {
        // client：远程通信客户端。
        var client = factory.CreateClient();
        // response：异步操作返回的 远端或方法返回的响应对象。
        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        // client：远程通信客户端。
        return client;
    }

    /// <summary>读取Single Floor并返回结果。</summary>
    private static async Task<string> ReadSingleFloorAsync(HttpClient client, string building)
    {
        // document：已解析的结构化文档。
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/buildings"));
        // entry：集合或映射中的单个条目。
        var entry = document.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == building);
        return entry.GetProperty("floors")[0].GetProperty("name").GetString()!;
    }

    /// <summary>读取Camera Password并返回结果。</summary>
    private static string? ReadCameraPassword(string json, string roomName)
    {
        // document：已解析的结构化文档。
        using var document = JsonDocument.Parse(json);
        // room：当前关联的教室。
        var room = document.RootElement.GetProperty("rooms").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == roomName);
        return room.GetProperty("camera").GetProperty("password").GetString();
    }
}
