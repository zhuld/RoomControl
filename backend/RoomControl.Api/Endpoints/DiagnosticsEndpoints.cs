using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>管理端运行诊断：进程、数据库、迁移与设备计数。</summary>
internal static class DiagnosticsEndpoints
{
    public static IEndpointRouteBuilder MapDiagnosticsEndpoints(this IEndpointRouteBuilder api)
    {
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
            var appliedMigrations = db.Database.GetAppliedMigrations().Count();
            var pendingMigrations = db.Database.GetPendingMigrations().Count();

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

            long uptimeSeconds = 0;
            try
            {
                using var process = Process.GetCurrentProcess();
                uptimeSeconds = Math.Max(0, (long)(DateTime.Now - process.StartTime).TotalSeconds);
            }
            catch (Exception)
            {
                // 个别受限环境不允许读取进程启动时间；诊断接口降级为 0，不影响其它字段。
            }

            return Results.Ok(new
            {
                uptimeSeconds,
                controllers = new { online = onlineControllers, total = totalControllers },
                pulses = new { success = snapshot.PulseSuccess, failure = snapshot.PulseFailure },
                joinUpdates = snapshot.JoinUpdates,
                connectionChanges = snapshot.ConnectionChanges,
                cameras = new
                {
                    activeSessions = snapshot.CameraSessions,
                    rejectedRequests = snapshot.CameraSessionsRejected
                },
                database = new
                {
                    appliedMigrations,
                    pendingMigrations,
                    sizeBytes = databaseSize,
                    freeDiskBytes
                },
                logDirectory = LogPaths.ResolveDirectory(configuration)
            });
        }).RequireAuthorization("AdminOnly");

        return api;
    }
}
