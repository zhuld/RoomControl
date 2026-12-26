using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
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
            long uptimeSeconds = 0;
            try
            {
                // process：保存process值。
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

        // api：保存api值。
        return api;
    }
}
