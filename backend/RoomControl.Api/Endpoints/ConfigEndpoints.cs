using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>配置迁移接口：导出与导入楼栋、教室、中控、控制点、任务及站点设置等业务配置。</summary>
internal static class ConfigEndpoints
{
    /// <summary>注册配置导入导出相关的 HTTP 路由，仅管理员可用。</summary>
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
