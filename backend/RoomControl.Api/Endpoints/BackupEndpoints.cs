using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>管理端数据库备份：手动创建与查看现有快照。</summary>
internal static class BackupEndpoints
{
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapPost("/backups", async (BackupService service, CancellationToken cancellationToken) =>
        {
            var backup = await service.CreateAsync(cancellationToken);
            return Results.Created("/api/backups", backup);
        }).RequireAuthorization("AdminOnly");

        api.MapGet("/backups", (BackupService service) => Results.Ok(service.List()))
            .RequireAuthorization("AdminOnly");

        return api;
    }
}
