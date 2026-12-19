using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

internal static class SiteEndpoints
{
    public static IEndpointRouteBuilder MapSiteEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapPut("/branding", async (
            UpdateBrandingRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (displayName, subtitle, logo) = DefinitionValidation.NormalizeBranding(
                request.DisplayName, request.Subtitle, request.LogoDataUrl);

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

        api.MapGet("/recording-storage", async (
            CameraRecordingService recordings, CancellationToken cancellationToken) =>
            Results.Ok(await recordings.GetStorageSettingsAsync(cancellationToken)))
            .Produces<RecordingStorageSettingsResponse>()
            .RequireAuthorization("AdminOnly");

        api.MapPut("/recording-storage", async (
            UpdateRecordingStorageSettingsRequest request,
            CameraRecordingService recordings, CancellationToken cancellationToken) =>
            Results.Ok(await recordings.UpdateStorageSettingsAsync(request.RecordingRoot, cancellationToken)))
            .Produces<RecordingStorageSettingsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireAuthorization("AdminOnly");

        return api;
    }
}

