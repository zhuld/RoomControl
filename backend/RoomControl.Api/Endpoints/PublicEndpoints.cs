using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>登录页与探针使用的匿名端点。</summary>
internal static class PublicEndpoints
{
    public static IEndpointRouteBuilder MapPublicEndpoints(this IEndpointRouteBuilder app, string apiVersion)
    {
        // 登录页可匿名读取品牌；账号列表同样公开，但单独受限流保护。
        app.MapGet("/api/branding", async (
            ControlDbContext db,
            SiteTimeZone siteTimeZone,
            CancellationToken cancellationToken) =>
        {
            var settings = await db.SiteSettings.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            return Results.Ok(new
            {
                DisplayName = settings?.DisplayName ?? SiteSettings.DefaultDisplayName,
                Subtitle = settings?.Subtitle ?? SiteSettings.DefaultSubtitle,
                LogoDataUrl = settings?.LogoDataUrl,
                // 任务时间按站点时区解释，界面据此提示用户。
                TimeZoneId = siteTimeZone.Id
            });
        }).AllowAnonymous();

        // 前端状态栏分别显示 Web 与 API 版本，便于现场核对升级是否已生效。
        app.MapGet("/api/version", () => Results.Ok(new { version = apiVersion })).AllowAnonymous();

        // 健康检查用于安装脚本与反向代理探活。live 只表示进程存活，ready 额外验证数据库与磁盘。
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/health/ready", CheckReadyAsync);
        app.MapGet("/health/mediamtx", async (
            HttpContext context,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await mediaMtx.IsAvailableAsync(cancellationToken)
                ? (IResult)Results.Ok(new { status = "ok" })
                : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "MediaMTX unavailable");
        }).AllowAnonymous()
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        // 保留原有 /health 语义，兼容现有安装脚本与反向代理探针。
        app.MapGet("/health", CheckReadyAsync);

        return app;
    }

    private static async Task<IResult> CheckReadyAsync(
        ControlDbContext db,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Database unavailable");
        }

        var minimumFreeMb = configuration.GetValue("Diagnostics:MinimumFreeDiskMegabytes", 512);
        var dataSource = db.Database.GetDbConnection().DataSource;
        if (minimumFreeMb > 0 && DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes))
        {
            if (freeBytes < minimumFreeMb * 1024L * 1024L)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Low disk space",
                    detail: $"数据库所在磁盘剩余空间不足 {minimumFreeMb} MB。");
            }

            return Results.Ok(new
            {
                status = "ok",
                database = "ok",
                disk = "ok",
                freeDiskBytes = freeBytes
            });
        }

        // 内存库或无法读取磁盘信息时，不把磁盘作为就绪条件。
        return Results.Ok(new { status = "ok", database = "ok", disk = "unknown" });
    }
}
