using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>管理端运行诊断：进程、数据库与设备计数。</summary>
internal static class DiagnosticsEndpoints
{
    /// <summary>注册Diagnostics Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapDiagnosticsEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/diagnostics", async (
            ControlDbContext db,
            RoomControlDiagnostics diagnostics,
            IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            // snapshot：保存snapshot值。
            var snapshot = diagnostics.Snapshot();
            // totalControllers：保存total Controllers值。
            var totalControllers = await db.Controllers.CountAsync(cancellationToken);
            // onlineControllers：保存online Controllers值。
            var onlineControllers = await db.Controllers.CountAsync(
                item => item.IsOnline,
                cancellationToken);
            // dataSource：保存data Source值。
            var dataSource = db.Database.GetDbConnection().DataSource;
            // databaseSize：保存database Size值。
            long? databaseSize = null;
            if (!string.IsNullOrWhiteSpace(dataSource) &&
                !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(dataSource))
            {
                databaseSize = new FileInfo(dataSource).Length;
            }

            // freeDiskBytes：保存free Disk Bytes值。
            long? freeDiskBytes = DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes)
                ? freeBytes
                : null;

            // uptimeSeconds：保存uptime Seconds值。
            var uptimeSeconds = GetUptimeSeconds();

            return Results.Ok(new
            {
                uptimeSeconds,
                controllers = new { online = onlineControllers, total = totalControllers },
                pulses = new { success = snapshot.PulseSuccess, failure = snapshot.PulseFailure },
                joinUpdates = snapshot.JoinUpdates,
                connectionChanges = snapshot.ConnectionChanges,
                // 旧版 MJPEG 共享预览已移除，保留字段形状以兼容既有诊断客户端。
                cameras = new { activeSessions = 0, rejectedRequests = 0 },
                database = new
                {
                    sizeBytes = databaseSize,
                    freeDiskBytes
                },
                logDirectory = LogPaths.ResolveDirectory(configuration)
            });
        }).RequireAuthorization("AdminOnly");

        api.MapGet("/system/status", async (
            HttpContext context,
            ControlDbContext db,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            MediaMtxClient mediaMtx,
            MediaMtxProcessService mediaMtxProcess,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var apiVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var uptimeSeconds = GetUptimeSeconds();

            // dataSource：保存data Source值。
            var dataSource = db.Database.GetDbConnection().DataSource;
            // databaseConnected：保存database Connected值。
            var databaseConnected = await db.Database.CanConnectAsync(cancellationToken);
            // databaseSize：保存database Size值。
            long? databaseSize = null;
            if (databaseConnected &&
                !string.IsNullOrWhiteSpace(dataSource) &&
                !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(dataSource))
            {
                databaseSize = new FileInfo(dataSource).Length;
            }

            // freeDiskBytes：保存free Disk Bytes值。
            long? freeDiskBytes = DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes) ? freeBytes : null;
            // onlineControllers/totalControllers：保存online Controllers/total Controllers值。
            int? onlineControllers = null;
            int? totalControllers = null;
            if (databaseConnected)
            {
                totalControllers = await db.Controllers.CountAsync(cancellationToken);
                onlineControllers = await db.Controllers.CountAsync(
                    item => item.IsOnline,
                    cancellationToken);
            }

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

            // mediaMtxAvailable：保存media Mtx Available值。
            var mediaMtxAvailable = await mediaMtx.IsAvailableAsync(cancellationToken);
            // mediaMtxVersion：保存media Mtx Version值。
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
                new SystemMediaMtxStatus(
                    mediaMtxAvailable ? "available" : "unavailable",
                    mediaMtxVersion,
                    mediaMtxProcess.IsManaged),
                new SystemControllerStatus(onlineControllers, totalControllers)));
        })
            .Produces<SystemStatusResponse>()
            .RequireAuthorization("AdminOnly");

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

        // api：保存api值。
        return api;
    }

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

    private static async Task<RemoteProbeResult> ProbeRemoteServiceAsync(
        IHttpClientFactory httpClientFactory,
        string clientName,
        string path,
        string mode,
        string fallbackVersion,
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

            // remoteStatus：保存remote Status值。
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

    private static long GetUptimeSeconds()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Math.Max(0, (long)(DateTime.Now - process.StartTime).TotalSeconds);
        }
        catch (Exception)
        {
            // 个别受限环境不允许读取进程启动时间；诊断接口降级为 0，不影响其它字段。
            return 0;
        }
    }

    private sealed record RemoteModuleStatus(
        string? Version,
        long? UptimeSeconds,
        RemoteMediaDatabaseStatus? MediaDatabase);

    private sealed record RemoteMediaDatabaseStatus(string? Status, long? SizeBytes, long? FreeDiskBytes);

    private sealed record RemoteProbeResult(SystemServiceStatus Service, SystemDatabaseStatus? Database);
}
