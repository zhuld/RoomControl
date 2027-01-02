using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;
using RoomControl.Gateway;

namespace RoomControl.Api.Endpoints;

/// <summary>管理端运行诊断：进程、数据库与设备计数。</summary>
internal static class DiagnosticsEndpoints
{
    /// <summary>注册运行诊断、服务状态汇总与模块启停控制端点。</summary>
    public static IEndpointRouteBuilder MapDiagnosticsEndpoints(this IEndpointRouteBuilder api)
    {
        // GET /api/diagnostics：返回进程运行指标、中控在线数、数据库大小与日志目录，仅管理员可读。
        api.MapGet("/diagnostics", async (
            ControlDbContext db,
            RoomControlDiagnostics diagnostics,
            IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            var snapshot = diagnostics.Snapshot();
            var totalControllers = await db.Controllers.CountAsync(cancellationToken);
            var onlineControllers = await db.Controllers.CountAsync(
                item => item.IsOnline,
                cancellationToken);
            // 内存数据库或尚未落盘时无法获取文件大小与磁盘剩余空间，对应字段返回 null。
            var dataSource = db.Database.GetDbConnection().DataSource;
            long? databaseSize = null;
            if (!string.IsNullOrWhiteSpace(dataSource) &&
                !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(dataSource))
            {
                databaseSize = new FileInfo(dataSource).Length;
            }

            long? freeDiskBytes = DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes)
                ? freeBytes
                : null;

            return Results.Ok(new
            {
                uptimeSeconds = ProcessUptime.Seconds(),
                controllers = new { online = onlineControllers, total = totalControllers },
                pulses = new { success = snapshot.PulseSuccess, failure = snapshot.PulseFailure },
                joinUpdates = snapshot.JoinUpdates,
                connectionChanges = snapshot.ConnectionChanges,
                // 旧版 MJPEG 共享预览已删除，保留字段形状以兼容既有诊断客户端。
                cameras = new { activeSessions = 0, rejectedRequests = 0 },
                database = new
                {
                    sizeBytes = databaseSize,
                    freeDiskBytes
                },
                logDirectory = LogPaths.ResolveDirectory(configuration)
            });
        }).RequireAuthorization("AdminOnly");

        // GET /api/system/status：聚合 API、数据库、独立宿主、MediaMTX 与中控设备状态，
        // 独立宿主不可达时仍返回 200 并将对应模块标记为 unavailable，供设置页状态卡片展示与启停控制。
        api.MapGet("/system/status", async (
            HttpContext context,
            ControlDbContext db,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            MediaMtxClient mediaMtx,
            MediaMtxProcessService mediaMtxProcess,
            CancellationToken cancellationToken) =>
        {
            // 状态数据实时变化，禁止浏览器或代理缓存。
            context.Response.Headers.CacheControl = "no-store";
            var apiVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var uptimeSeconds = ProcessUptime.Seconds();

            var dataSource = db.Database.GetDbConnection().DataSource;
            var databaseConnected = await db.Database.CanConnectAsync(cancellationToken);
            long? databaseSize = null;
            if (databaseConnected &&
                !string.IsNullOrWhiteSpace(dataSource) &&
                !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(dataSource))
            {
                databaseSize = new FileInfo(dataSource).Length;
            }

            long? freeDiskBytes = DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes) ? freeBytes : null;
            // 核心库不可连接时中控计数无法读取，返回 null 由前端显示为未知。
            int? onlineControllers = null;
            int? totalControllers = null;
            if (databaseConnected)
            {
                totalControllers = await db.Controllers.CountAsync(cancellationToken);
                onlineControllers = await db.Controllers.CountAsync(
                    item => item.IsOnline,
                    cancellationToken);
            }

            var realtimeTask = RealtimeHostConfiguration.IsRemote(configuration)
                ? ProbeRemoteServiceAsync(
                    httpClientFactory, "RealtimeHost", "internal/realtime/v1/status",
                    "Remote", null, "无法连接独立实时状态宿主。", cancellationToken)
                : Task.FromResult(new RemoteProbeResult(
                    ServiceStatus("InProcess", "ok", HostVersions.Realtime, uptimeSeconds, null), null));
            var schedulerTask = SchedulerHostConfiguration.IsRemote(configuration)
                ? ProbeRemoteServiceAsync(
                    httpClientFactory, "SchedulerHost", "internal/scheduler/v1/status",
                    "Remote", null, "无法连接独立定时任务宿主。", cancellationToken)
                : Task.FromResult(new RemoteProbeResult(
                    ServiceStatus("InProcess", "ok", HostVersions.Scheduler, uptimeSeconds, null), null));

            var mediaRemote = MediaHostConfiguration.IsRemote(configuration);
            SystemServiceStatus media;
            SystemDatabaseStatus mediaDatabase;
            if (mediaRemote)
            {
                var mediaProbe = await ProbeRemoteServiceAsync(
                    httpClientFactory,
                    "media-host",
                    "internal/media/v1/status",
                    "Remote",
                    HostVersions.Media,
                    "无法连接独立媒体服务。",
                    cancellationToken);
                media = mediaProbe.Service;
                mediaDatabase = mediaProbe.Database ?? new SystemDatabaseStatus("unavailable", null, null);
            }
            else
            {
                media = ServiceStatus("InProcess", "ok", HostVersions.Media, uptimeSeconds, null);
                mediaDatabase = await GetLocalMediaDatabaseStatusAsync(
                    configuration,
                    db.Database.GetDbConnection().ConnectionString,
                    cancellationToken);
            }

            var gatewayRemote = ControllerGatewayConfiguration.IsRemote(configuration);
            var controllerGateway = gatewayRemote
                ? (await ProbeRemoteServiceAsync(
                    httpClientFactory,
                    "ControllerGateway",
                    "internal/v1/status",
                    "Remote",
                    HostVersions.Gateway,
                    "无法连接独立 CIP 网关。",
                    cancellationToken)).Service
                : ServiceStatus("InProcess", "ok", HostVersions.Gateway, uptimeSeconds, null);

            var mediaMtxAvailable = await mediaMtx.IsAvailableAsync(cancellationToken);
            string? mediaMtxVersion = null;
            if (mediaMtxAvailable)
            {
                try
                {
                    mediaMtxVersion = await mediaMtx.GetVersionAsync(cancellationToken);
                }
                catch (CameraUnavailableException)
                {
                    // 控制 API 可用但版本查询失败时仍标记运行中，仅版本显示未知。
                }
            }

            return Results.Ok(new SystemStatusResponse(
                new SystemApiStatus(apiVersion, uptimeSeconds, LogPaths.ResolveDirectory(configuration)),
                new SystemDatabaseStatus(
                    databaseConnected ? "ok" : "unavailable",
                    databaseSize,
                    freeDiskBytes),
                mediaDatabase,
                media,
                controllerGateway,
                (await realtimeTask).Service,
                (await schedulerTask).Service,
                new SystemMediaMtxStatus(
                    mediaMtxAvailable ? "available" : "unavailable",
                    mediaMtxVersion,
                    mediaMtxProcess.IsManaged),
                new SystemControllerStatus(onlineControllers, totalControllers)));
        })
            .Produces<SystemStatusResponse>()
            .RequireAuthorization("AdminOnly");

        // POST /api/system/modules/{moduleId}/control：启停/重启指定模块；同步完成返回 200，异步挂起（如 API 自身重启）返回 202。
        api.MapPost("/system/modules/{moduleId}/control", async (
            string moduleId,
            SystemModuleControlRequest request,
            ModuleControlService moduleControl,
            CancellationToken cancellationToken) =>
        {
            var action = ParseModuleControlAction(request.Action);
            var result = await moduleControl.ControlAsync(moduleId, action, cancellationToken);
            var response = new SystemModuleControlResponse(
                moduleId,
                action.ToString().ToLowerInvariant(),
                result.Message,
                result.Pending);
            return result.Pending
                ? Results.Accepted(value: response)
                : Results.Ok(response);
        })
            .Produces<SystemModuleControlResponse>(StatusCodes.Status200OK)
            .Produces<SystemModuleControlResponse>(StatusCodes.Status202Accepted)
            .RequireAuthorization("AdminOnly");

        return api;
    }

    // 解析并校验模块控制动作，仅接受 start/stop/restart（忽略大小写与首尾空白）。
    private static ModuleControlAction ParseModuleControlAction(string? action) =>
        action?.Trim().ToLowerInvariant() switch
        {
            "start" => ModuleControlAction.Start,
            "stop" => ModuleControlAction.Stop,
            "restart" => ModuleControlAction.Restart,
            _ => throw new ArgumentException("模块控制操作只支持 start、stop、restart。")
        };

    private static SystemServiceStatus ServiceStatus(
        string mode,
        string status,
        string? version,
        long? uptimeSeconds,
        string? detail) =>
        new(mode, status, version, uptimeSeconds, detail);

    // 进程内媒体模式下探测本地媒体库：解析连接串、尝试打开连接并读取文件大小与磁盘剩余空间。
    private static async Task<SystemDatabaseStatus> GetLocalMediaDatabaseStatusAsync(
        IConfiguration configuration,
        string controlConnectionString,
        CancellationToken cancellationToken)
    {
        string connectionString;
        try
        {
            connectionString = MediaStorageConnectionString.Resolve(configuration, controlConnectionString);
        }
        catch (InvalidOperationException)
        {
            return new SystemDatabaseStatus("unavailable", null, null);
        }

        var builder = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = builder.DataSource;
        // 只读打开已存在的媒体库文件，不在状态查询时创建新文件。
        builder.Mode = SqliteOpenMode.ReadWrite;
        var connected = false;
        try
        {
            await using var connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(cancellationToken);
            connected = true;
        }
        catch (SqliteException)
        {
            // 媒体数据库不可打开时仅在状态页标记不可用，不影响其它模块。
        }

        long? databaseSize = connected &&
            !string.IsNullOrWhiteSpace(dataSource) &&
            !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(dataSource)
            ? new FileInfo(dataSource).Length
            : null;
        long? freeDiskBytes = DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes) ? freeBytes : null;
        return new SystemDatabaseStatus(connected ? "ok" : "unavailable", databaseSize, freeDiskBytes);
    }

    // 探测独立宿主的内部状态端点：2 秒超时，连接或解析失败时标记为 unavailable。
    private static async Task<RemoteProbeResult> ProbeRemoteServiceAsync(
        IHttpClientFactory httpClientFactory,
        string clientName,
        string path,
        string mode,
        string? fallbackVersion,
        string failureDetail,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client = httpClientFactory.CreateClient(clientName);
            using var response = await client.GetAsync(path, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return UnavailableProbe(mode, failureDetail);
            }

            // 仅在调用方显式提供回退版本时使用；新宿主未上报版本则保持未知。
            var remoteStatus = await response.Content.ReadFromJsonAsync<RemoteModuleStatus>(timeout.Token);
            var version = string.IsNullOrWhiteSpace(remoteStatus?.Version)
                ? fallbackVersion
                : remoteStatus!.Version;
            var database = remoteStatus?.MediaDatabase is { } info
                ? new SystemDatabaseStatus(info.Status ?? "unavailable", info.SizeBytes, info.FreeDiskBytes)
                : null;
            return new RemoteProbeResult(
                ServiceStatus(mode, "ok", version, remoteStatus?.UptimeSeconds, null),
                database);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UnavailableProbe(mode, failureDetail);
        }
        catch (HttpRequestException)
        {
            return UnavailableProbe(mode, failureDetail);
        }
        catch (JsonException)
        {
            return UnavailableProbe(mode, failureDetail);
        }
    }

    private static RemoteProbeResult UnavailableProbe(string mode, string failureDetail) =>
        new(ServiceStatus(mode, "unavailable", null, null, failureDetail), null);

    private sealed record RemoteModuleStatus(
        string? Version,
        long? UptimeSeconds,
        RemoteMediaDatabaseStatus? MediaDatabase);

    private sealed record RemoteMediaDatabaseStatus(string? Status, long? SizeBytes, long? FreeDiskBytes);

    private sealed record RemoteProbeResult(SystemServiceStatus Service, SystemDatabaseStatus? Database);
}
