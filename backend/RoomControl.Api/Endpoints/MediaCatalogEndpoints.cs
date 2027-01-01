using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>供独立媒体宿主查询教室目录与摄像头凭据的内部端点；仅在远程媒体模式下映射，并受内部 HMAC 认证保护。</summary>
internal static class MediaCatalogEndpoints
{
    /// <summary>注册内部教室目录查询端点；进程内媒体模式下不暴露该接口。</summary>
    public static void MapMediaCatalogEndpoints(this WebApplication app)
    {
        if (!MediaHostConfiguration.IsRemote(app.Configuration))
            return;

        // POST /internal/media/v1/rooms：按 ID 批量读取教室；仅当请求单个教室且 IncludeCameraCredentials=true 时返回解密后的摄像头凭据。
        app.MapPost("/internal/media/v1/rooms", async (
            HttpContext context,
            MediaCatalogRequest request,
            IDbContextFactory<ControlDbContext> contextFactory,
            ICameraSecretProtector secretProtector,
            CancellationToken cancellationToken) =>
        {
            // 限制单次查询量，并仅允许单教室查询携带凭据，减少敏感信息暴露面。
            if (request.RoomIds is null || request.RoomIds.Length > 10000 ||
                (request.IncludeCameraCredentials && request.RoomIds.Length != 1))
                return Results.BadRequest();

            context.Response.Headers.CacheControl = "no-store";
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var rooms = await db.Rooms.AsNoTracking()
                .Include(room => room.Cameras)
                .Where(room => request.RoomIds.Contains(room.Id))
                .ToListAsync(cancellationToken);
            // 未请求凭据时把主机、RTSP 地址与账号密码置空，只返回教室定位与码流配置。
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
                    ? secretProtector.Unprotect(room.CameraPassword) : string.Empty,
                Cameras = room.Cameras.Select(camera => new RoomCamera
                {
                    Id = camera.Id,
                    RoomId = camera.RoomId,
                    Name = camera.Name,
                    SortOrder = camera.SortOrder,
                    Host = request.IncludeCameraCredentials ? camera.Host : string.Empty,
                    Port = camera.Port,
                    Channel = camera.Channel,
                    Stream = camera.Stream,
                    Username = request.IncludeCameraCredentials ? camera.Username : string.Empty,
                    Password = request.IncludeCameraCredentials
                        ? secretProtector.Unprotect(camera.Password) : string.Empty,
                    RtspUrl = request.IncludeCameraCredentials ? camera.RtspUrl : string.Empty
                }).ToList()
            }).ToArray());
        }).ExcludeFromDescription();
    }
}
