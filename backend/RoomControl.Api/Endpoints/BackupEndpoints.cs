using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>管理端数据库备份：手动创建与查看现有快照。</summary>
internal static class BackupEndpoints
{
    /// <summary>注册Backup Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapPost("/backups", async (BackupService service, CancellationToken cancellationToken) =>
        {
            // backup：异步操作返回的 迁移或轮转前创建的备份。
            var backup = await service.CreateAsync(cancellationToken);
            return Results.Created("/api/backups", backup);
        }).RequireAuthorization("AdminOnly");

        api.MapGet("/backups", (BackupService service) => Results.Ok(service.List()))
            .RequireAuthorization("AdminOnly");

        // api：保存api值。
        return api;
    }
}
