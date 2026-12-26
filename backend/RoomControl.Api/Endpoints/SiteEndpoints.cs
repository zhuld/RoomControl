using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Site Endpoints相关的 HTTP API。</summary>
internal static class SiteEndpoints
{
    /// <summary>注册Site Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapSiteEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapPut("/branding", async (
            UpdateBrandingRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (displayName, subtitle, logo) = DefinitionValidation.NormalizeBranding(
                request.DisplayName, request.Subtitle, request.LogoDataUrl);

            // settings：异步操作返回的 当前加载或待保存的设置。
            var settings = await db.SiteSettings
                .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            if (settings is null)
            {
                settings = new SiteSettings { Id = SiteSettings.SingletonId };
                db.SiteSettings.Add(settings);
            }

            settings.DisplayName = displayName;
            settings.Subtitle = subtitle;
            settings.LogoDataUrl = logo;
            await db.SaveChangesAsync(cancellationToken);
            return Results.Ok(new { settings.DisplayName, settings.Subtitle, settings.LogoDataUrl });
        }).RequireAuthorization("AdminOnly");

        // api：保存api值。
        return api;
    }
}
