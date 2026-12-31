using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using RoomControl.Media.Host;

// 媒体宿主程序入口。作为独立进程运行，负责媒体数据库读写、录像管理与文件访问，
// 通过带 HMAC 签名的内部 HTTP 接口与核心 API 通信。

var mediaHostVersion = typeof(MediaHostMarker).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // 服务模式下工作目录可能是系统目录，固定从程序所在目录读取 appsettings 与配置文件。
    ContentRootPath = AppContext.BaseDirectory
});

// 加载 .env 环境变量文件（如存在），用于开发或部署时的配置覆盖。
DotEnvConfiguration.LoadIfPresent(builder);

// 注册为 Windows 服务，服务名称为 "RoomControl.Media"。
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl.Media");

// 验证并解析媒体宿主监听地址，默认 http://127.0.0.1:5092。
var listen = MediaTransportSecurity.ValidateEndpoint(
    builder.Configuration["MediaHost:ListenUrl"] ?? "http://127.0.0.1:5092", "MediaHost:ListenUrl");

// 验证并解析核心 API 端点地址（MediaHost:CoreEndpoint），用于内部服务间调用。
var core = MediaTransportSecurity.ValidateEndpoint(builder.Configuration["MediaHost:CoreEndpoint"],
    "MediaHost:CoreEndpoint");

// 验证内部 API 调用使用的共享密钥（MediaHost:SharedKey）。
var key = MediaTransportSecurity.ValidateKey(builder.Configuration["MediaHost:SharedKey"], "MediaHost:SharedKey");

// 读取 MediaMtx API 地址配置（若存在），用于媒体服务器集成。
_ = MediaMtxConfiguration.GetApiUrl(builder.Configuration);

// 解析媒体数据库连接字符串：优先使用 ConnectionStrings:Media；
// 否则尝试从 ConnectionStrings:RoomControl 推导媒体数据库路径。
var configuredMedia = builder.Configuration.GetConnectionString("Media");
var coreConnection = builder.Configuration.GetConnectionString("RoomControl");
var connection = !string.IsNullOrWhiteSpace(configuredMedia)
    ? configuredMedia
    : !string.IsNullOrWhiteSpace(coreConnection)
        ? MediaStorageConnectionString.Resolve(builder.Configuration, coreConnection)
        : throw new InvalidOperationException(
            "必须设置 ConnectionStrings:Media（或 ConnectionStrings:RoomControl 以推导媒体数据库路径），指向已迁移的媒体数据库。");

// 验证 SQLite 连接字符串：必须指向已存在的持久化数据库文件，禁止内存数据库或 file: URI。
var sqlite = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connection);
if (string.IsNullOrWhiteSpace(sqlite.DataSource) || sqlite.DataSource == ":memory:" ||
    sqlite.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !File.Exists(sqlite.DataSource))
    throw new InvalidOperationException("媒体服务必须使用已经迁移的持久化 SQLite 数据库文件。");

// 绑定媒体宿主监听 URL。
builder.WebHost.UseUrls(listen.ToString());

// 将解析后的媒体数据库连接字符串回写到配置，供后续 DbContext 使用。
builder.Configuration["ConnectionStrings:RoomControl"] = connection;

// 数据库单实例锁，防止多个媒体宿主进程并发写入同一数据库。
builder.Services.AddSingleton(_ => SingleInstanceLock.AcquireDatabase(connection));

// 媒体数据库上下文工厂，使用 SQLite。
builder.Services.AddDbContextFactory<MediaDbContext>(options => options.UseSqlite(connection));

// 媒体操作协调器，用于互斥执行需要独占访问的媒体操作（如备份、教室废弃）。
builder.Services.AddSingleton<MediaOperationCoordinator>();

// 录像预览服务单例。
builder.Services.AddSingleton<RecordingPreviewService>();

// 摄像头密码保护器：媒体宿主独立进程不持有加密密钥，按明文透传。
builder.Services.AddSingleton<ICameraSecretProtector, MediaHostCameraSecretProtector>();

// 配置用于访问核心 API 教室目录的 HttpClient，基地址为核心 API，禁止自动重定向，
// 并附加内部 HMAC 签名处理器。
builder.Services.AddHttpClient("media-catalog", http => http.BaseAddress = core)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    .AddHttpMessageHandler(() => new InternalHttpSignatureHandler(key));

// 注册远程教室目录实现，通过 "media-catalog" HttpClient 访问核心 API。
builder.Services.AddSingleton<IMediaRoomCatalog>(services => new RemoteMediaRoomCatalog(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("media-catalog")));

// 配置 MediaMtx 客户端 HttpClient，请求超时设为 10 秒；不跟随重定向且不经过系统代理。
builder.Services.AddHttpClient<MediaMtxClient>(http => http.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    });

// 录像服务单例，实现 IMediaService 接口。
builder.Services.AddSingleton<CameraRecordingService>();

// 将 IMediaService 指向 CameraRecordingService 实现。
builder.Services.AddSingleton<IMediaService>(services => services.GetRequiredService<CameraRecordingService>());

var app = builder.Build();

// 获取并持有数据库单实例锁，确保进程启动即独占数据库。
_ = app.Services.GetRequiredService<SingleInstanceLock>();

// 启动时验证媒体数据库已完成核心录制到媒体的迁移（migration ID: core-recordings-to-media-v1）。
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
    if (!await db.Migrations.AnyAsync(item => item.Id == "core-recordings-to-media-v1"))
        throw new InvalidOperationException("媒体数据库尚未迁移；先在进程内模式完成迁移再启动媒体服务。");
}

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));

// 对 /internal/media 路径前缀下的请求启用内部 HMAC 签名认证。
app.UseInternalRequestAuthentication("/internal/media", key);

// 全局异常处理中间件：将参数异常、未找到异常和冲突异常分别映射为 400/404/409，
// 并以 JSON 格式返回 MediaHostError。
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

/// <summary>
/// 获取媒体宿主状态：数据库连接、数据库文件大小与剩余磁盘空间。
/// </summary>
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

/// <summary>
/// 媒体命令入口：根据 Operation 字段分发录像列表、状态查询、启停录制、
/// 删除、教室废弃/还原、保留期管理、文件信息查询等操作。
/// </summary>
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
            // 查询指定建筑/楼层/教室在时间范围内的录像列表。
            return Results.Ok(await media.ListAsync(command.Building, command.Floor, command.RoomId,
                command.StartUtc, command.EndUtc, access, cancellationToken));
        case "status":
            // 获取指定教室的录制状态。
            return Results.Ok(await media.GetStatusAsync(roomId, cancellationToken));
        case "start":
            // 启动指定教室的录制，要求提供操作人、用户标识与录像中转读取令牌。
            return Results.Ok(await media.StartAsync(roomId, command.Actor ?? throw new ArgumentException("缺少操作人。"),
                command.UserId ?? throw new ArgumentException("缺少用户标识。"),
                command.RelayToken ?? throw new ArgumentException("缺少录像中转令牌。"), cancellationToken));
        case "stop":
            // 停止指定教室的录制，非管理员只能停止自己发起的录像；无权限时返回 null。
            return Results.Ok(await media.StopAsync(roomId, access, cancellationToken));
        case "reconcile":
            // 执行录制状态对账。
            return Results.Ok(await media.ReconcileAsync(cancellationToken));
        case "delete-recording":
            // 删除指定录像（可选仅在空时删除），要求提供用户标识。
            await media.DeleteAsync(roomId, recordingId, command.OnlyIfEmpty,
                command.UserId ?? throw new ArgumentException("缺少用户标识。"), cancellationToken);
            return Results.Ok(true);
        case "delete-segment":
            // 删除指定录像分段。
            return Results.Ok(await media.DeleteSegmentAsync(roomId, recordingId, segmentId, access, cancellationToken));
        case "trash-rooms":
            // 独占锁下废弃指定教室的所有录制。
            await coordinator.RunExclusiveAsync(async () =>
            {
                await media.TrashRoomsAsync(command.RoomIds ?? throw new ArgumentException("缺少教室标识。"), cancellationToken);
                return true;
            }, cancellationToken);
            return Results.Ok(true);
        case "get-retention":
            // 获取回收站保留天数。
            return Results.Ok(await media.GetTrashRetentionDaysAsync(cancellationToken));
        case "set-retention":
            // 设置回收站保留天数，要求提供天数值。
            await media.SetTrashRetentionDaysAsync(command.Days ?? throw new ArgumentException("缺少保留天数。"), cancellationToken);
            return Results.Ok(true);
        case "list-trash":
            // 列出回收站中的录制项。
            return Results.Ok(await media.ListTrashAsync(access, cancellationToken));
        case "restore-trash":
            // 从回收站还原指定分段。
            return Results.Ok(await media.RestoreTrashAsync(segmentId, access, cancellationToken));
        case "delete-trash":
            // 从回收站删除指定分段。
            await media.DeleteTrashAsync(segmentId, cancellationToken);
            return Results.Ok(true);
        case "clear-trash":
            // 清空回收站。
            await media.ClearTrashAsync(cancellationToken);
            return Results.Ok(true);
        case "purge-trash":
            // 清理已过期的回收站项。
            await media.PurgeExpiredTrashAsync(cancellationToken);
            return Results.Ok(true);
        case "recording-rooms":
            // 获取有录制记录的教室 ID 列表。
            return Results.Ok(await media.GetRecordingRoomIdsAsync(cancellationToken));
        case "trash-audit":
            // 获取指定分段的回收站审计信息，不存在时返回 204。
            var audit = await media.GetTrashAuditInfoAsync(segmentId, cancellationToken);
            return audit is null ? Results.NoContent() : Results.Ok(audit);
        case "recording-file-info":
        case "preview-file-info":
        case "trash-file-info":
            // 查询录制/预览/回收站文件的元信息（文件名与长度）。
            var file = await OpenFileAsync(media, command.Operation[..^5], roomId, recordingId, segmentId, cancellationToken);
            await using (file.Content)
                return Results.Ok(new MediaHostFileInfo(file.FileName, file.Content.Length));
        default:
            return Results.BadRequest(new MediaHostError("未知的媒体操作。"));
    }
});

/// <summary>
/// 下载媒体文件（录制、预览或回收站文件），支持 HTTP Range 请求，响应禁用缓存。
/// </summary>
app.MapGet("/internal/media/v1/file/{operation}/{segmentId:guid}", async (
    string operation, Guid segmentId, Guid? roomId, Guid? recordingId,
    IMediaService media, HttpContext context, CancellationToken cancellationToken) =>
{
    var file = await OpenFileAsync(media, operation, roomId ?? Guid.Empty,
        recordingId ?? Guid.Empty, segmentId, cancellationToken);
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(file.Content, "video/mp4", enableRangeProcessing: true);
});

/// <summary>
/// 创建媒体数据库备份（VACUUM INTO），在独占锁下执行，返回 octet-stream 文件流。
/// </summary>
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
/// 根据操作类型打开媒体文件下载流。
/// </summary>
/// <param name="media">媒体服务实例。</param>
/// <param name="operation">操作类型：trash-file、recording-file、preview-file。</param>
/// <param name="roomId">教室 ID。</param>
/// <param name="recordingId">录像 ID。</param>
/// <param name="segmentId">分段 ID。</param>
/// <param name="cancellationToken">取消令牌。</param>
/// <returns>媒体文件下载任务。</returns>
static Task<MediaDownload> OpenFileAsync(
    IMediaService media, string operation, Guid roomId, Guid recordingId, Guid segmentId, CancellationToken cancellationToken) =>
    operation switch
    {
        "trash-file" => media.OpenTrashDownloadAsync(segmentId, cancellationToken),
        "recording-file" => media.OpenDownloadAsync(roomId, recordingId, segmentId, false, cancellationToken),
        "preview-file" => media.OpenDownloadAsync(roomId, recordingId, segmentId, true, cancellationToken),
        _ => throw new ArgumentException("未知的媒体文件操作。")
    };
