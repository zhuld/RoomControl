using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using RoomControl.Media.Host;

var mediaHostVersion = typeof(MediaHostMarker).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // 服务模式下工作目录是系统目录，固定从程序所在目录读取 appsettings 与配置。
    ContentRootPath = AppContext.BaseDirectory
});
DotEnvConfiguration.LoadIfPresent(builder);
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl.Media");
var listen = MediaTransportSecurity.ValidateEndpoint(
    builder.Configuration["MediaHost:ListenUrl"] ?? "http://127.0.0.1:5092", "MediaHost:ListenUrl");
var core = MediaTransportSecurity.ValidateEndpoint(builder.Configuration["MediaHost:CoreEndpoint"],
    "MediaHost:CoreEndpoint");
var key = MediaTransportSecurity.ValidateKey(builder.Configuration["MediaHost:SharedKey"], "MediaHost:SharedKey");
_ = MediaMtxConfiguration.GetApiUrl(builder.Configuration);
var configuredMedia = builder.Configuration.GetConnectionString("Media");
var coreConnection = builder.Configuration.GetConnectionString("RoomControl");
var connection = !string.IsNullOrWhiteSpace(configuredMedia)
    ? configuredMedia
    : !string.IsNullOrWhiteSpace(coreConnection)
        ? MediaStorageConnectionString.Resolve(builder.Configuration, coreConnection)
        : throw new InvalidOperationException(
            "必须设置 ConnectionStrings:Media（或 ConnectionStrings:RoomControl 以推导媒体数据库路径），指向已迁移的媒体数据库。");
var sqlite = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connection);
if (string.IsNullOrWhiteSpace(sqlite.DataSource) || sqlite.DataSource == ":memory:" ||
    sqlite.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !File.Exists(sqlite.DataSource))
    throw new InvalidOperationException("媒体服务必须使用已经迁移的持久化 SQLite 数据库文件。");

builder.WebHost.UseUrls(listen.ToString());
builder.Configuration["ConnectionStrings:RoomControl"] = connection;
builder.Services.AddSingleton(_ => SingleInstanceLock.AcquireDatabase(connection));
builder.Services.AddDbContextFactory<MediaDbContext>(options => options.UseSqlite(connection));
builder.Services.AddSingleton<MediaOperationCoordinator>();
builder.Services.AddSingleton<RecordingPreviewService>();
builder.Services.AddSingleton<ICameraSecretProtector, MediaHostCameraSecretProtector>();
builder.Services.AddHttpClient("media-catalog", http => http.BaseAddress = core)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
    .AddHttpMessageHandler(() => new InternalHttpSignatureHandler(key));
builder.Services.AddSingleton<IMediaRoomCatalog>(services => new RemoteMediaRoomCatalog(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("media-catalog")));
builder.Services.AddHttpClient<MediaMtxClient>(http => http.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<CameraRecordingService>();
builder.Services.AddSingleton<IMediaService>(services => services.GetRequiredService<CameraRecordingService>());

var app = builder.Build();
_ = app.Services.GetRequiredService<SingleInstanceLock>();
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
    if (!await db.Migrations.AnyAsync(item => item.Id == "core-recordings-to-media-v1"))
        throw new InvalidOperationException("媒体数据库尚未迁移；先在进程内模式完成迁移再启动媒体服务。");
}

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.UseInternalRequestAuthentication("/internal/media", key);
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or ConflictException)
    {
        context.Response.StatusCode = exception switch
        {
            ArgumentException => StatusCodes.Status400BadRequest,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status409Conflict
        };
        await context.Response.WriteAsJsonAsync(new MediaHostError(exception.Message));
    }
});

app.MapGet("/internal/media/v1/status", async (
    IDbContextFactory<MediaDbContext> databaseFactory, CancellationToken cancellationToken) =>
{
    await using var database = await databaseFactory.CreateDbContextAsync(cancellationToken);
    var databaseConnected = await database.Database.CanConnectAsync(cancellationToken);
    var dataSource = sqlite.DataSource;
    long? databaseSize = databaseConnected &&
        !string.IsNullOrWhiteSpace(dataSource) &&
        File.Exists(dataSource)
        ? new FileInfo(dataSource).Length
        : null;
    long? freeDiskBytes = DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes) ? freeBytes : null;
    return Results.Ok(new
    {
        version = mediaHostVersion,
        uptimeSeconds = GetUptimeSeconds(),
        mediaDatabase = new
        {
            status = databaseConnected ? "ok" : "unavailable",
            sizeBytes = databaseSize,
            freeDiskBytes
        }
    });
});

app.MapPost("/internal/media/v1/command", async (
    MediaHostCommand command, IMediaService media, MediaOperationCoordinator coordinator, CancellationToken cancellationToken) =>
{
    var access = new RecordingAccess(command.UserId ?? Guid.Empty, command.IsAdmin);
    var roomId = command.RoomId ?? Guid.Empty;
    var recordingId = command.RecordingId ?? Guid.Empty;
    var segmentId = command.SegmentId ?? Guid.Empty;
    switch (command.Operation)
    {
        case "list":
            return Results.Ok(await media.ListAsync(command.Building, command.Floor, command.RoomId,
                command.StartUtc, command.EndUtc, access, cancellationToken));
        case "status":
            return Results.Ok(await media.GetStatusAsync(roomId, cancellationToken));
        case "start":
            return Results.Ok(await media.StartAsync(roomId, command.Actor ?? throw new ArgumentException("缺少操作人。"),
                command.UserId ?? throw new ArgumentException("缺少用户标识。"), cancellationToken));
        case "stop":
            return Results.Ok(await media.StopAsync(roomId, cancellationToken));
        case "reconcile":
            return Results.Ok(await media.ReconcileAsync(cancellationToken));
        case "delete-recording":
            await media.DeleteAsync(roomId, recordingId, command.OnlyIfEmpty,
                command.UserId ?? throw new ArgumentException("缺少用户标识。"), cancellationToken);
            return Results.Ok(true);
        case "delete-segment":
            return Results.Ok(await media.DeleteSegmentAsync(roomId, recordingId, segmentId, access, cancellationToken));
        case "trash-rooms":
            await coordinator.RunExclusiveAsync(async () =>
            {
                await media.TrashRoomsAsync(command.RoomIds ?? throw new ArgumentException("缺少教室标识。"), cancellationToken);
                return true;
            }, cancellationToken);
            return Results.Ok(true);
        case "get-retention":
            return Results.Ok(await media.GetTrashRetentionDaysAsync(cancellationToken));
        case "set-retention":
            await media.SetTrashRetentionDaysAsync(command.Days ?? throw new ArgumentException("缺少保留天数。"), cancellationToken);
            return Results.Ok(true);
        case "list-trash":
            return Results.Ok(await media.ListTrashAsync(access, cancellationToken));
        case "restore-trash":
            return Results.Ok(await media.RestoreTrashAsync(segmentId, access, cancellationToken));
        case "delete-trash":
            await media.DeleteTrashAsync(segmentId, cancellationToken);
            return Results.Ok(true);
        case "clear-trash":
            await media.ClearTrashAsync(cancellationToken);
            return Results.Ok(true);
        case "purge-trash":
            await media.PurgeExpiredTrashAsync(cancellationToken);
            return Results.Ok(true);
        case "recording-rooms":
            return Results.Ok(await media.GetRecordingRoomIdsAsync(cancellationToken));
        case "trash-audit":
            var audit = await media.GetTrashAuditInfoAsync(segmentId, cancellationToken);
            return audit is null ? Results.NoContent() : Results.Ok(audit);
        case "recording-file-info":
        case "preview-file-info":
        case "trash-file-info":
            var file = await OpenFileAsync(media, command.Operation[..^5], roomId, recordingId, segmentId, cancellationToken);
            await using (file.Content)
                return Results.Ok(new MediaHostFileInfo(file.FileName, file.Content.Length));
        default:
            return Results.BadRequest(new MediaHostError("未知的媒体操作。"));
    }
});

app.MapGet("/internal/media/v1/file/{operation}/{segmentId:guid}", async (
    string operation, Guid segmentId, Guid? roomId, Guid? recordingId,
    IMediaService media, HttpContext context, CancellationToken cancellationToken) =>
{
    var file = await OpenFileAsync(media, operation, roomId ?? Guid.Empty,
        recordingId ?? Guid.Empty, segmentId, cancellationToken);
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(file.Content, "video/mp4", enableRangeProcessing: true);
});

app.MapGet("/internal/media/v1/backup", async (
    IDbContextFactory<MediaDbContext> factory, MediaOperationCoordinator coordinator, CancellationToken cancellationToken) =>
{
    var file = await coordinator.RunExclusiveAsync(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"roomcontrol-media-{Guid.NewGuid():N}.db");
        var created = false;
        try
        {
            await using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                created = true;
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.OpenConnectionAsync(cancellationToken);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "VACUUM INTO $path";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$path";
            parameter.Value = path;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        }
        catch
        {
            if (created)
                File.Delete(path);
            throw;
        }
    }, cancellationToken);
    return Results.File(file, "application/octet-stream");
});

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

static Task<MediaDownload> OpenFileAsync(
    IMediaService media, string operation, Guid roomId, Guid recordingId, Guid segmentId, CancellationToken cancellationToken) =>
    operation switch
    {
        "trash-file" => media.OpenTrashDownloadAsync(segmentId, cancellationToken),
        "recording-file" => media.OpenDownloadAsync(roomId, recordingId, segmentId, false, cancellationToken),
        "preview-file" => media.OpenDownloadAsync(roomId, recordingId, segmentId, true, cancellationToken),
        _ => throw new ArgumentException("未知的媒体文件操作。")
    };
