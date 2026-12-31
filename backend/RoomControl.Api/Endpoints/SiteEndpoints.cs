using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>站点品牌设置（站点名称、副标题与 Logo）的管理接口。</summary>
internal static class SiteEndpoints
{
    /// <summary>注册站点品牌修改端点，要求 <c>AdminOnly</c> 权限。</summary>
    public static IEndpointRouteBuilder MapSiteEndpoints(this IEndpointRouteBuilder api)
    {
        // PUT /api/branding：管理员更新品牌信息，缺失单例记录时自动创建，返回规范化后的品牌字段。
        api.MapPut("/branding", async (
            UpdateBrandingRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (displayName, subtitle, logo) = DefinitionValidation.NormalizeBranding(
                request.DisplayName, request.Subtitle, request.LogoDataUrl);

            var settings = await db.SiteSettings
                .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            // 站点设置全局仅一条（固定主键 SingletonId），首次保存时按需插入。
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

        return api;
    }
}
