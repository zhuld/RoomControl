using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

internal static class MediaCatalogEndpoints
{
    public static void MapMediaCatalogEndpoints(this WebApplication app)
    {
        if (!MediaHostConfiguration.IsRemote(app.Configuration))
            return;

        app.MapPost("/internal/media/v1/rooms", async (
            HttpContext context,
            MediaCatalogRequest request,
            IDbContextFactory<ControlDbContext> contextFactory,
            ICameraSecretProtector secretProtector,
            CancellationToken cancellationToken) =>
        {
            if (request.RoomIds is null || request.RoomIds.Length > 10000 ||
                (request.IncludeCameraCredentials && request.RoomIds.Length != 1))
                return Results.BadRequest();

            context.Response.Headers.CacheControl = "no-store";
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var rooms = await db.Rooms.AsNoTracking()
                .Where(room => request.RoomIds.Contains(room.Id))
                .ToListAsync(cancellationToken);
            return Results.Ok(rooms.Select(room => new Room
            {
                Id = room.Id,
                Name = room.Name,
                Building = room.Building,
                Floor = room.Floor,
                CameraHost = request.IncludeCameraCredentials ? room.CameraHost : string.Empty,
                CameraChannel = room.CameraChannel,
                CameraStream = room.CameraStream,
                CameraRtspUrl = request.IncludeCameraCredentials ? room.CameraRtspUrl : string.Empty,
                CameraUsername = request.IncludeCameraCredentials ? room.CameraUsername : string.Empty,
                CameraPassword = request.IncludeCameraCredentials
                    ? secretProtector.Unprotect(room.CameraPassword) : string.Empty
            }).ToArray());
        });
    }
}
