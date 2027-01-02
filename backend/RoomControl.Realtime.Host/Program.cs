using System.Security.Claims;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Realtime;
using RoomControl.Api.Services;
using RoomControl.Gateway;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

DotEnvConfiguration.LoadIfPresent(builder);
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl.Realtime");

var listenUrl = builder.Configuration["RealtimeHost:ListenUrl"] ?? "http://127.0.0.1:5093";
var key = InternalHttpSecurity.ValidateSharedKey(
    builder.Configuration["RealtimeHost:SharedKey"],
    "RealtimeHost:SharedKey");
var connectionString = builder.Configuration.GetConnectionString("RoomControl")
    ?? throw new InvalidOperationException("必须设置 ConnectionStrings:RoomControl。");

if (!Uri.TryCreate(listenUrl, UriKind.Absolute, out var listenUri) ||
    listenUri.Scheme != Uri.UriSchemeHttp && listenUri.Scheme != Uri.UriSchemeHttps)
{
    throw new InvalidOperationException("RealtimeHost:ListenUrl 必须是有效的 HTTP 或 HTTPS URL。");
}
if (listenUri.Scheme == Uri.UriSchemeHttp &&
    (!IPAddress.TryParse(listenUri.Host, out var address) ||
     !IPAddress.IsLoopback(address)) &&
    !string.Equals(listenUri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("实时宿主使用 HTTP 时只能监听 loopback 地址；远程部署必须启用 HTTPS。");
}

builder.WebHost.UseUrls(listenUrl);
builder.Services.AddDbContext<ControlDbContext>(options => options.UseSqlite(connectionString));
builder.Services.AddScoped<UserService>();
builder.Services.AddSingleton<RealtimeHub>();
builder.Services.AddSingleton<RealtimeConnectionRegistry>();
builder.Services.AddSingleton<RealtimeSessionValidator>();
builder.Services.AddSingleton<ControlWebSocketHandler>();
builder.Services.AddHostedService<RealtimeConnectionMonitor>();

var keys = StartupConfigurationValidator.PrepareKeysDirectory(builder.Configuration);
builder.Services
    .AddDataProtection()
    .SetApplicationName("RoomControl")
    .PersistKeysToFileSystem(new DirectoryInfo(keys));

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "RoomControl.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = builder.Configuration.GetValue("Authentication:RequireHttps", false)
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = SessionLifetime.SlidingLifetime;
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseWebSockets();
app.UseInternalRequestAuthentication("/internal/realtime", key);
app.Use(async (context, next) =>
{
    if (context.Request.Path == RealtimeProtocol.Path)
    {
        var origin = context.Request.Headers.Origin.ToString().TrimEnd('/');
        var expected = $"{context.Request.Scheme}://{context.Request.Host}".TrimEnd('/');
        if (origin.Length > 0 && !string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }

    await next();
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));

app.MapGet("/internal/realtime/v1/status", () => Results.Ok(new
{
    version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
    uptimeSeconds = ProcessUptime.Seconds()
}));

app.MapPost("/internal/realtime/v1/publish", (
    RealtimePublishRequest request,
    RealtimeHub hub) =>
{
    if (!string.IsNullOrWhiteSpace(request.EventName) && request.RoomId is { } roomId)
    {
        hub.PublishToRoom(roomId, request.EventName, request.Payload);
    }
    else if (!string.IsNullOrWhiteSpace(request.EventName) && request.ControllerId is { } controllerId &&
             request.EventName == RealtimeEvents.ControllerTraffic)
    {
        var entry = System.Text.Json.JsonSerializer.Deserialize<ControllerTrafficEntry>(
            request.Payload,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        if (entry is not null)
        {
            hub.PublishToControllerTraffic(controllerId, entry);
        }
    }

    return Results.Accepted();
});

var handler = app.Services.GetRequiredService<ControlWebSocketHandler>();
app.Map(RealtimeProtocol.Path, handler.HandleAsync).RequireAuthorization();

await app.RunAsync();
