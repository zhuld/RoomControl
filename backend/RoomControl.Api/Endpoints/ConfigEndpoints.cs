using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

internal static class ConfigEndpoints
{
    public static IEndpointRouteBuilder MapConfigEndpoints(this IEndpointRouteBuilder api)
    {
        // 配置导入导出仅管理员可用；文件包含业务配置，不含账号与操作日志。
        // 摄像头密码默认脱敏，只有显式传 includeSecrets=true 时才随文件导出。
        api.MapGet("/config/export", async (
            bool? includeSecrets,
            ConfigTransferService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.ExportAsync(includeSecrets ?? false, cancellationToken))
        ).RequireAuthorization("AdminOnly");

        api.MapPost("/config/import", async (
            ConfigDocument? document,
            ConfigTransferService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.ReplaceAsync(document, cancellationToken))
        ).RequireAuthorization("AdminOnly");

        return api;
    }
}

