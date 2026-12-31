using System.Diagnostics;
using System.Text;
using RoomControl.Gateway;

// 网关宿主程序入口。作为独立进程运行，负责 CIP 设备长连接、重连、命令转发，
// 通过带 HMAC 签名的内部 HTTP 接口与核心 API 通信。

var gatewayVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // 服务模式下工作目录可能是系统目录，固定从程序所在目录读取 appsettings 与配置文件。
    ContentRootPath = AppContext.BaseDirectory
});

// 注册为 Windows 服务，服务名称为 "RoomControl.Gateway"。
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl.Gateway");

// 加载 .env 环境变量文件（如存在），用于开发或部署时的配置覆盖。
DotEnvConfiguration.LoadIfPresent(builder);

// 验证内部 API 调用使用的共享密钥（Gateway:SharedKey），要求至少 32 个 UTF-8 字节。
var sharedKey = builder.Configuration["Gateway:SharedKey"];
if (string.IsNullOrWhiteSpace(sharedKey) || Encoding.UTF8.GetByteCount(sharedKey) < 32)
{
    throw new InvalidOperationException("必须设置 Gateway:SharedKey，且至少包含 32 个 UTF-8 字节。");
}
var normalizedSharedKey = sharedKey.Trim();
if (normalizedSharedKey.StartsWith("replace-with", StringComparison.OrdinalIgnoreCase) ||
    normalizedSharedKey.StartsWith("change-me", StringComparison.OrdinalIgnoreCase) ||
    normalizedSharedKey.StartsWith("changeme", StringComparison.OrdinalIgnoreCase) ||
    normalizedSharedKey.StartsWith("example-secret", StringComparison.OrdinalIgnoreCase) ||
    normalizedSharedKey.StartsWith("your-secret", StringComparison.OrdinalIgnoreCase) ||
    normalizedSharedKey.StartsWith("placeholder", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("Gateway:SharedKey 不能使用示例占位符，请替换为随机生成的密钥。");
}

// 验证并解析网关监听地址，默认 http://127.0.0.1:5091。
var listenUrl = builder.Configuration["Gateway:ListenUrl"] ?? "http://127.0.0.1:5091";
if (!Uri.TryCreate(listenUrl, UriKind.Absolute, out var listenUri) ||
    (listenUri.Scheme != Uri.UriSchemeHttp && listenUri.Scheme != Uri.UriSchemeHttps))
{
    throw new InvalidOperationException("Gateway:ListenUrl 必须是有效的 HTTP 或 HTTPS URL。");
}

// HTTP 模式下只允许监听 loopback 地址；远程部署必须启用 HTTPS。
if (listenUri.Scheme == Uri.UriSchemeHttp &&
    !string.Equals(listenUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
    (!System.Net.IPAddress.TryParse(listenUri.Host, out var address) ||
     !System.Net.IPAddress.IsLoopback(address)))
{
    throw new InvalidOperationException("网关使用 HTTP 时只能监听 loopback 地址；远程部署必须启用 HTTPS。");
}

// 绑定网关监听 URL。
builder.WebHost.UseUrls(listenUrl);
builder.Services.AddSingleton<ControllerAdapterFactory>();

// 将 IControllerAdapterFactory 指向 ControllerAdapterFactory 实现。
builder.Services.AddSingleton<IControllerAdapterFactory>(services =>
    services.GetRequiredService<ControllerAdapterFactory>());

// 进程内控制器网关实现，负责 CIP 设备 TCP 连接与命令收发。
builder.Services.AddSingleton<InProcessControllerGateway>();

// 将 IControllerGateway 指向 InProcessControllerGateway 实现。
builder.Services.AddSingleton<IControllerGateway>(services =>
    services.GetRequiredService<InProcessControllerGateway>());

// 控制器网关事件日志，记录设备连接状态、加入更新、状态刷新等事件。
builder.Services.AddSingleton<ControllerGatewayEventJournal>();

var app = builder.Build();
var journal = app.Services.GetRequiredService<ControllerGatewayEventJournal>();

// 将事件日志附加到控制器网关，订阅各类设备事件。
journal.Attach(app.Services.GetRequiredService<IControllerGateway>());

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));

// 对 /internal/v1 路径前缀下的请求启用内部 HMAC 签名认证。
app.UseInternalRequestAuthentication("/internal/v1", sharedKey);

var gateway = app.Services.GetRequiredService<IControllerGateway>();

/// <summary>
/// 批量应用控制器配置：注册控制器并下发配置到设备。
/// </summary>
app.MapPost("/internal/v1/controllers/apply", async (
    IReadOnlyCollection<ControllerEndpoint> controllers) =>
{
    journal.RegisterControllers(controllers);
    await gateway.ApplyAsync(controllers, app.Lifetime.ApplicationStopping);
    return Results.NoContent();
});

/// <summary>
/// 刷新所有在线控制器的状态；设备断开时只记录调试日志，不影响整体请求。
/// </summary>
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

/// <summary>
/// 刷新指定控制器的状态。
/// </summary>
app.MapPost("/internal/v1/controllers/{controllerId:guid}/refresh", async (
    Guid controllerId,
    CancellationToken cancellationToken) =>
{
    await gateway.RequestStateRefreshAsync(controllerId, cancellationToken);
    return Results.Accepted();
});

/// <summary>
/// 获取网关版本与运行时间。
/// </summary>
app.MapGet("/internal/v1/status", () => Results.Ok(new { version = gatewayVersion, uptimeSeconds = GetUptimeSeconds() }));

/// <summary>
/// 获取所有控制器的当前快照。
/// </summary>
app.MapGet("/internal/v1/snapshot", () => Results.Ok(journal.GetSnapshot()));

/// <summary>
/// 获取指定序列号之后的控制器网关事件列表。
/// </summary>
app.MapGet("/internal/v1/events", (long after) => Results.Ok(journal.GetEvents(after)));

/// <summary>
/// 查询指定控制器的连接状态。
/// </summary>
app.MapGet("/internal/v1/controllers/{controllerId:guid}/connected", (Guid controllerId) =>
    Results.Ok(new ConnectionResponse(gateway.IsConnected(controllerId))));

/// <summary>
/// 向指定控制器发送数字脉冲命令（Join）。
/// </summary>
app.MapPost("/internal/v1/controllers/{controllerId:guid}/pulse", async (
    Guid controllerId,
    JoinCommand command,
    CancellationToken cancellationToken) =>
    await SendCommandAsync(
        () => gateway.SendDigitalPulseAsync(controllerId, command.JoinNumber, cancellationToken)));

/// <summary>
/// 向指定控制器发送模拟量命令。
/// </summary>
app.MapPost("/internal/v1/controllers/{controllerId:guid}/analog", async (
    Guid controllerId,
    AnalogCommand command,
    CancellationToken cancellationToken) =>
    await SendCommandAsync(
        () => gateway.SendAnalogAsync(controllerId, command.JoinNumber, command.Value, cancellationToken)));

/// <summary>
/// 向指定控制器发送串行命令。
/// </summary>
app.MapPost("/internal/v1/controllers/{controllerId:guid}/serial", async (
    Guid controllerId,
    SerialCommand command,
    CancellationToken cancellationToken) =>
    await SendCommandAsync(
        () => gateway.SendSerialAsync(controllerId, command.JoinNumber, command.Value, cancellationToken)));

await app.RunAsync();

/// <summary>
/// 获取当前进程的运行时间（秒），获取失败时返回 0。
/// </summary>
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

/// <summary>
/// 发送控制器命令的通用封装：执行发送操作，捕获设备不可用异常并返回 503。
/// </summary>
/// <param name="send">发送操作委托。</param>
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

/// <summary>
/// 控制器连接状态响应。
/// </summary>
internal sealed record ConnectionResponse(bool IsConnected);

/// <summary>
/// 数字脉冲命令请求（Join 号）。
/// </summary>
internal sealed record JoinCommand(int JoinNumber);

/// <summary>
/// 模拟量命令请求（Join 号与数值）。
/// </summary>
internal sealed record AnalogCommand(int JoinNumber, ushort Value);

/// <summary>
/// 串行命令请求（Join 号与字符串数值）。
/// </summary>
internal sealed record SerialCommand(int JoinNumber, string Value);

public partial class Program;
