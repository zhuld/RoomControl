using Microsoft.EntityFrameworkCore;
using System.Net;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using RoomControl.Scheduler.Host;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

DotEnvConfiguration.LoadIfPresent(builder);
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl.Scheduler");

var listenUrl = builder.Configuration["SchedulerHost:ListenUrl"] ?? "http://127.0.0.1:5094";
var key = InternalHttpSecurity.ValidateSharedKey(
    builder.Configuration["SchedulerHost:SharedKey"],
    "SchedulerHost:SharedKey");
var gatewayEndpoint = builder.Configuration["Gateway:Endpoint"]
    ?? throw new InvalidOperationException("必须设置 Gateway:Endpoint。");
var gatewayKey = InternalHttpSecurity.ValidateSharedKey(
    builder.Configuration["Gateway:SharedKey"],
    "Gateway:SharedKey");
var connectionString = builder.Configuration.GetConnectionString("RoomControl")
    ?? throw new InvalidOperationException("必须设置 ConnectionStrings:RoomControl。");

if (!Uri.TryCreate(listenUrl, UriKind.Absolute, out var listenUri) ||
    listenUri.Scheme != Uri.UriSchemeHttp && listenUri.Scheme != Uri.UriSchemeHttps)
{
    throw new InvalidOperationException("SchedulerHost:ListenUrl 必须是有效的 HTTP 或 HTTPS URL。");
}
if (listenUri.Scheme == Uri.UriSchemeHttp &&
    (!IPAddress.TryParse(listenUri.Host, out var address) ||
     !IPAddress.IsLoopback(address)) &&
    !string.Equals(listenUri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("调度宿主使用 HTTP 时只能监听 loopback 地址；远程部署必须启用 HTTPS。");
}

builder.WebHost.UseUrls(listenUrl);
builder.Services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SiteTimeZone>();
builder.Services.AddSingleton<AuditLogWriter>();

builder.Services.AddHttpClient<SchedulerHostCommandSender>(client =>
{
    client.BaseAddress = new Uri(gatewayEndpoint.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseProxy = false
}).AddHttpMessageHandler(() => new InternalHttpSignatureHandler(gatewayKey));
builder.Services.AddSingleton<IControlCommandSender>(services =>
    services.GetRequiredService<SchedulerHostCommandSender>());

builder.Services.AddSingleton<ScheduleService>();
builder.Services.AddHostedService<ScheduleReconciliationService>();

builder.Services.AddQuartz(quartz =>
{
    quartz.AddJob<ScheduledControlJob>(options =>
        options.WithIdentity("scheduled-control-job").StoreDurably());
});
builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

var app = builder.Build();
app.UseInternalRequestAuthentication("/internal/scheduler", key);
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));
app.MapGet("/internal/scheduler/v1/status", () =>
    Results.Ok(new
    {
        status = "ready",
        mode = "remote",
        version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
        uptimeSeconds = ProcessUptime.Seconds()
    }));

app.MapPost("/internal/scheduler/v1/reconcile", async (
    ScheduleService schedules,
    CancellationToken cancellationToken) =>
    Results.Ok(await schedules.ReconcileAsync(cancellationToken)));

app.MapPost("/internal/scheduler/v1/run/{scheduleId:guid}", async (
    Guid scheduleId,
    ISchedulerFactory schedulerFactory,
    CancellationToken cancellationToken) =>
{
    var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
    var jobKey = new JobKey(scheduleId.ToString());
    if (await scheduler.Exists(jobKey, cancellationToken))
    {
        await scheduler.TriggerJob(jobKey, new JobDataMap { ["runOnce"] = "true" }, cancellationToken);
        return Results.Accepted();
    }

    var job = JobBuilder.Create<ScheduledControlJob>()
        .WithIdentity($"run-once-{Guid.NewGuid():N}")
        .UsingJobData("scheduleId", scheduleId.ToString())
        .UsingJobData("runOnce", "true")
        .Build();
    var trigger = TriggerBuilder.Create()
        .WithIdentity($"run-once-trigger-{Guid.NewGuid():N}")
        .ForJob(job)
        .StartNow()
        .Build();
    await scheduler.ScheduleJob(job, trigger, cancellationToken: cancellationToken);
    return Results.Accepted();
});

var scheduleService = app.Services.GetRequiredService<ScheduleService>();
await scheduleService.RestoreAsync(CancellationToken.None);

await app.RunAsync();
