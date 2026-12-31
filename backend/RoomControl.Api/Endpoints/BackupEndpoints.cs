using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>管理端数据库备份：手动创建与查看现有快照。</summary>
internal static class BackupEndpoints
{
    /// <summary>注册管理员数据库备份相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder api)
    {
        // POST /api/backups：立即创建一份核心库与媒体库快照，返回新备份的元信息。
        api.MapPost("/backups", async (BackupService service, CancellationToken cancellationToken) =>
        {
            var backup = await service.CreateAsync(cancellationToken);
            return Results.Created("/api/backups", backup);
        }).RequireAuthorization("AdminOnly");

        // GET /api/backups：列出已有备份文件及大小、时间等元数据。
        api.MapGet("/backups", (BackupService service) => Results.Ok(service.List()))
            .RequireAuthorization("AdminOnly");

        return api;
    }
}
