using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RoomControl.Gateway;

var gatewayVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // 服务模式下工作目录是系统目录，固定从程序所在目录读取 appsettings 与配置。
    ContentRootPath = AppContext.BaseDirectory
});
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl.Gateway");
var sharedKey = builder.Configuration["Gateway:SharedKey"];
if (string.IsNullOrWhiteSpace(sharedKey) || Encoding.UTF8.GetByteCount(sharedKey) < 32)
{
    throw new InvalidOperationException("必须设置 Gateway:SharedKey，且至少包含 32 个 UTF-8 字节。");
}

var listenUrl = builder.Configuration["Gateway:ListenUrl"] ?? "http://127.0.0.1:5091";
if (!Uri.TryCreate(listenUrl, UriKind.Absolute, out var listenUri) ||
    (listenUri.Scheme != Uri.UriSchemeHttp && listenUri.Scheme != Uri.UriSchemeHttps))
{
    throw new InvalidOperationException("Gateway:ListenUrl 必须是有效的 HTTP 或 HTTPS URL。");
}

if (listenUri.Scheme == Uri.UriSchemeHttp &&
    !string.Equals(listenUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
    (!System.Net.IPAddress.TryParse(listenUri.Host, out var address) ||
     !System.Net.IPAddress.IsLoopback(address)))
{
    throw new InvalidOperationException("网关使用 HTTP 时只能监听 loopback 地址；远程部署必须启用 HTTPS。");
}

builder.WebHost.UseUrls(listenUrl);
builder.Services.AddSingleton<ControllerAdapterFactory>();
builder.Services.AddSingleton<IControllerAdapterFactory>(services =>
    services.GetRequiredService<ControllerAdapterFactory>());
builder.Services.AddSingleton<InProcessControllerGateway>();
builder.Services.AddSingleton<IControllerGateway>(services =>
    services.GetRequiredService<InProcessControllerGateway>());
builder.Services.AddSingleton<ControllerGatewayEventJournal>();

var app = builder.Build();
var journal = app.Services.GetRequiredService<ControllerGatewayEventJournal>();
journal.Attach(app.Services.GetRequiredService<IControllerGateway>());

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/internal/v1"))
    {
        var provided = context.Request.Headers["X-RoomControl-Gateway-Key"].ToString();
        var expectedBytes = Encoding.UTF8.GetBytes(sharedKey);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        if (providedBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }

    await next(context);
});

var gateway = app.Services.GetRequiredService<IControllerGateway>();
app.MapPost("/internal/v1/controllers/apply", async (
    IReadOnlyCollection<ControllerEndpoint> controllers) =>
{
    journal.RegisterControllers(controllers);
    await gateway.ApplyAsync(controllers, app.Lifetime.ApplicationStopping);
    return Results.NoContent();
});
app.MapPost("/internal/v1/controllers/refresh", async (CancellationToken cancellationToken) =>
{
    var snapshot = journal.GetSnapshot();
    foreach (var controller in snapshot.Controllers.Where(controller => controller.IsOnline))
    {
        try
        {
            await gateway.RequestStateRefreshAsync(controller.ControllerId, cancellationToken);
        }
        catch (ControllerNotConnectedException exception)
        {
            app.Logger.LogDebug(
                exception,
                "Controller {ControllerId} disconnected before its state refresh request.",
                controller.ControllerId);
        }
    }

    return Results.Accepted();
});
app.MapPost("/internal/v1/controllers/{controllerId:guid}/refresh", async (
    Guid controllerId,
    CancellationToken cancellationToken) =>
{
    await gateway.RequestStateRefreshAsync(controllerId, cancellationToken);
    return Results.Accepted();
});
app.MapGet("/internal/v1/status", () => Results.Ok(new { version = gatewayVersion, uptimeSeconds = GetUptimeSeconds() }));
app.MapGet("/internal/v1/snapshot", () => Results.Ok(journal.GetSnapshot()));
app.MapGet("/internal/v1/events", (long after) => Results.Ok(journal.GetEvents(after)));
app.MapGet("/internal/v1/controllers/{controllerId:guid}/connected", (Guid controllerId) =>
    Results.Ok(new ConnectionResponse(gateway.IsConnected(controllerId))));
app.MapPost("/internal/v1/controllers/{controllerId:guid}/pulse", async (
    Guid controllerId,
    JoinCommand command,
    CancellationToken cancellationToken) =>
    await SendCommandAsync(
        () => gateway.SendDigitalPulseAsync(controllerId, command.JoinNumber, cancellationToken)));
app.MapPost("/internal/v1/controllers/{controllerId:guid}/analog", async (
    Guid controllerId,
    AnalogCommand command,
    CancellationToken cancellationToken) =>
    await SendCommandAsync(
        () => gateway.SendAnalogAsync(controllerId, command.JoinNumber, command.Value, cancellationToken)));
app.MapPost("/internal/v1/controllers/{controllerId:guid}/serial", async (
    Guid controllerId,
    SerialCommand command,
    CancellationToken cancellationToken) =>
    await SendCommandAsync(
        () => gateway.SendSerialAsync(controllerId, command.JoinNumber, command.Value, cancellationToken)));

await app.RunAsync();

static long GetUptimeSeconds()
{
    try
    {
        using var process = Process.GetCurrentProcess();
        return Math.Max(0, (long)(DateTime.Now - process.StartTime).TotalSeconds);
    }
    catch (Exception)
    {
        return 0;
    }
}

static async Task<IResult> SendCommandAsync(Func<Task> send)
{
    try
    {
        await send();
        return Results.NoContent();
    }
    catch (ControllerNotConnectedException exception)
    {
        return Results.Problem(
            title: "Controller unavailable",
            detail: exception.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (IOException exception)
    {
        return Results.Problem(
            title: "Controller unavailable",
            detail: exception.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (System.Net.Sockets.SocketException exception)
    {
        return Results.Problem(
            title: "Controller unavailable",
            detail: exception.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

internal sealed record ConnectionResponse(bool IsConnected);
internal sealed record JoinCommand(int JoinNumber);
internal sealed record AnalogCommand(int JoinNumber, ushort Value);
internal sealed record SerialCommand(int JoinNumber, string Value);

public partial class Program;
