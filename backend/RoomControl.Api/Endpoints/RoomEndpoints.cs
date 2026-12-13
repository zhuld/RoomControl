using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

internal static class RoomEndpoints
{
    public static IEndpointRouteBuilder MapRoomEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/rooms", async (
            ControlDbContext db,
            ControllerStateStore stateStore,
            CancellationToken cancellationToken) =>
        {
            var rooms = await db.Rooms.AsNoTracking()
                .Include(room => room.Controller)
                .ThenInclude(controller => controller!.JoinMappings)
                .OrderBy(room => room.Name)
                .ToListAsync(cancellationToken);
            // 先取版本再读快照：若期间有推送，客户端看到的版本会落后于最新事件，
            // 下一次事件即可触发跳号校准，而不是误以为状态连续。
            var roomStateVersions = rooms.ToDictionary(
                room => room.Id,
                room => stateStore.GetRoomVersion(room.Id));

            var buildingSortOrders = await db.Buildings.AsNoTracking()
                .ToDictionaryAsync(building => building.Name, building => building.SortOrder, cancellationToken);
            var controllerIds = rooms.Where(room => room.Controller is not null)
                .Select(room => room.Controller!.Id)
                .ToArray();
            var snapshots = await db.JoinSnapshots.AsNoTracking()
                .Where(snapshot =>
                    controllerIds.Contains(snapshot.ControllerId) &&
                    snapshot.Kind == JoinKind.Digital)
                .ToDictionaryAsync(
                    snapshot => $"{snapshot.ControllerId}:{snapshot.JoinNumber}",
                    cancellationToken);

            JoinStateSnapshotResponse ReadSnapshot(Guid controllerId, int joinNumber)
            {
                var snapshot = snapshots.GetValueOrDefault($"{controllerId}:{joinNumber}");
                return new JoinStateSnapshotResponse(snapshot?.DigitalValue ?? false, snapshot?.LastReportedAtUtc);
            }

            return Results.Ok(rooms.Select(room => new
            {
                room.Id,
                room.Name,
                room.Building,
                BuildingSortOrder = buildingSortOrders.GetValueOrDefault(room.Building, int.MaxValue),
                room.Floor,
                room.Version,
                // 客户端用 epoch + version 判断实时事件是否连续，跳号时补拉单房间快照。
                StateEpoch = stateStore.StateEpoch,
                StateVersion = roomStateVersions.GetValueOrDefault(room.Id),
                // 摄像头只返回连接参数，密码不出网；是否接入由 host 是否为空判断。
                Camera = room.CameraHost.Length == 0
                    ? null
                    : new
                    {
                        room.CameraHost,
                        room.CameraPort,
                        room.CameraChannel,
                        room.CameraStream,
                        room.CameraUsername
                    },
                Controller = room.Controller is null ? null : new
                {
                    room.Controller.Id,
                    room.Controller.Name,
                    room.Controller.AdapterType,
                    room.Controller.Host,
                    room.Controller.Port,
                    room.Controller.Ipid,
                    room.Controller.Enabled,
                    room.Controller.IsOnline,
                    room.Controller.LastError,
                    Joins = room.Controller.JoinMappings
                        .Where(join => join.Kind == JoinKind.Digital)
                        .OrderBy(join => join.SortOrder)
                        .ThenBy(join => join.Name)
                        .Select(join => new
                        {
                            join.Id,
                            join.Name,
                            join.SendJoinNumber,
                            join.StateJoinNumber,
                            join.EnableJoinNumber,
                            join.ShowConfirmationPopup,
                            join.Version,
                            StateSnapshot = ReadSnapshot(room.Controller.Id, join.StateJoinNumber),
                            EnableSnapshot = join.EnableJoinNumber > 0
                                ? ReadSnapshot(room.Controller.Id, join.EnableJoinNumber)
                                : null
                        })
                }
            }));
        });

        // 单房间状态快照：客户端在实时事件跳号（缓冲区溢出、短暂断流）或重连后按版本补齐。
        api.MapGet("/rooms/{roomId:guid}/state", async (
            Guid roomId,
            ControlDbContext db,
            ControllerStateStore stateStore,
            CancellationToken cancellationToken) =>
        {
            // 先取版本再读快照，确保期间发生的推送会表现为版本跳号。
            var version = stateStore.GetRoomVersion(roomId);
            var room = await db.Rooms.AsNoTracking()
                .Include(item => item.Controller)
                .ThenInclude(controller => controller!.JoinMappings)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");

            if (room.Controller is null)
            {
                return Results.Ok(new
                {
                    roomId,
                    epoch = stateStore.StateEpoch,
                    version,
                    controller = (object?)null
                });
            }

            var snapshots = await db.JoinSnapshots.AsNoTracking()
                .Where(snapshot =>
                    snapshot.ControllerId == room.Controller.Id &&
                    snapshot.Kind == JoinKind.Digital)
                .ToDictionaryAsync(snapshot => snapshot.JoinNumber, cancellationToken);

            JoinStateSnapshotResponse Read(int joinNumber) =>
                snapshots.TryGetValue(joinNumber, out var snapshot)
                    ? new JoinStateSnapshotResponse(snapshot.DigitalValue, snapshot.LastReportedAtUtc)
                    : new JoinStateSnapshotResponse(false, null);

            return Results.Ok(new
            {
                roomId,
                epoch = stateStore.StateEpoch,
                version,
                controller = new
                {
                    room.Controller.Id,
                    room.Controller.IsOnline,
                    room.Controller.LastError,
                    room.Controller.UpdatedAtUtc,
                    Joins = room.Controller.JoinMappings
                        .Where(join => join.Kind == JoinKind.Digital)
                        .OrderBy(join => join.SortOrder)
                        .ThenBy(join => join.Name)
                        .Select(join => new
                        {
                            join.Id,
                            join.Name,
                            join.SendJoinNumber,
                            join.StateJoinNumber,
                            join.EnableJoinNumber,
                            join.ShowConfirmationPopup,
                            join.Version,
                            StateSnapshot = Read(join.StateJoinNumber),
                            EnableSnapshot = join.EnableJoinNumber > 0
                                ? Read(join.EnableJoinNumber)
                                : null
                        })
                }
            });
        });

        api.MapPost("/rooms", async (
            CreateRoomRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (name, building, floor) = EndpointHelpers.NormalizeRoom(request);
            await EndpointHelpers.EnsureLocationAsync(db, building, floor, cancellationToken);
            // 同一楼栋同一楼层内教室名称唯一，避免列表中无法区分。
            if (await db.Rooms.AnyAsync(room =>
                    room.Building == building &&
                    room.Floor == floor &&
                    room.Name == name,
                    cancellationToken))
            {
                throw new ConflictException($"「{building} · {floor}」已存在教室「{name}」，请使用其他名称。");
            }

            var room = new Room
            {
                Name = name,
                Building = building,
                Floor = floor
            };
            db.Rooms.Add(room);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/rooms/{room.Id}", new
            {
                room.Id,
                room.Name,
                room.Building,
                room.Floor,
                room.Version
            });
        }).RequireAuthorization("AdminOnly");

        api.MapPut("/rooms/{roomId:guid}", async (
            Guid roomId,
            CreateRoomRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (name, building, floor) = EndpointHelpers.NormalizeRoom(request);
            await EndpointHelpers.EnsureLocationAsync(db, building, floor, cancellationToken);
            var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            EndpointHelpers.EnsureVersion(room.Version, request.Version);
            if (await db.Rooms.AnyAsync(item =>
                    item.Id != roomId &&
                    item.Building == building &&
                    item.Floor == floor &&
                    item.Name == name,
                    cancellationToken))
            {
                throw new ConflictException($"「{building} · {floor}」已存在教室「{name}」，请使用其他名称。");
            }

            room.Name = name;
            room.Building = building;
            room.Floor = floor;
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/rooms/{roomId:guid}", async (
            Guid roomId,
            int? version,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.Include(item => item.Controller)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            EndpointHelpers.EnsureVersion(room.Version, version);
            if (room.Controller is { } controller)
            {
                await EndpointHelpers.DeleteControllerDependentsAsync(
                    db, scheduleService, manualTaskService, controller.Id, cancellationToken);
            }

            db.Rooms.Remove(room);
            await db.SaveChangesAsync(cancellationToken);
            // 删除教室会级联删除中控，通知连接管理器立即停止对应连接。
            configNotifier.Notify();
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // 网络摄像头：配置挂在教室上；浏览器无法播放 RTSP，由服务端代理海康 ISAPI 的 MJPEG 预览流。
        api.MapPut("/rooms/{roomId:guid}/camera", async (
            Guid roomId,
            SaveRoomCameraRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            RoomCameraConfig.Apply(
                room,
                request.Host,
                request.Port,
                request.Channel,
                request.Stream,
                request.Username,
                request.Password,
                secretProtector,
                subject: string.Empty);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapGet("/rooms/{roomId:guid}/camera/stream", async (
            Guid roomId,
            ControlDbContext db,
            CameraStreamHub cameraStreamHub,
            ICameraSecretProtector secretProtector,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.CameraHost.Length == 0)
            {
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            }

            var settings = new HikvisionCameraSettings(
                room.CameraHost,
                room.CameraPort,
                room.CameraChannel,
                room.CameraStream,
                room.CameraUsername,
                secretProtector.Unprotect(room.CameraPassword));
            using var preview = await cameraStreamHub.SubscribeAsync(room.Id, settings, cancellationToken);
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = preview.ContentType;
            httpContext.Response.Headers.CacheControl = "no-store";
            // 关闭响应缓冲，让 MJPEG 帧按摄像头节奏实时下发给浏览器。
            httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            try
            {
                await foreach (var frame in preview.Frames.ReadAllAsync(cancellationToken))
                {
                    await httpContext.Response.Body.WriteAsync(frame, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // 关闭预览窗口或切换教室时前端会中断长连接，属于正常结束。
            }
            catch (IOException)
            {
                // 摄像头断流或客户端提前断开。
            }

            return Results.Empty;
        });

        return api;
    }
}

