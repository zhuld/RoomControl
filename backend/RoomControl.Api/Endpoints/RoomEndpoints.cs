using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.WebUtilities;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>教室管理、摄像头 PTZ、录像检索/回放与 WebRTC 播放相关接口。</summary>
internal static class RoomEndpoints
{
    /// <summary>注册教室与摄像头/录像端点；默认继承 <c>/api</c> 的登录要求，写操作和录像管理按需追加 <c>AdminOnly</c> 或 <c>OperatorOrAdmin</c>。</summary>
    public static IEndpointRouteBuilder MapRoomEndpoints(this IEndpointRouteBuilder api)
    {
        // GET /api/rooms：已登录用户查询教室列表、摄像头配置摘要、数字控制点及最新状态快照；
        // 摄像头地址/用户名与中控主机端口等配置仅管理员可见，其余角色只拿到播放所需的最小信息。
        api.MapGet("/rooms", async (
            ClaimsPrincipal user,
            ControlDbContext db,
            ControllerStateStore stateStore,
            CancellationToken cancellationToken) =>
        {
            var isAdmin = user.IsInRole(UserRoleExtensions.AdminName);
            var rooms = await db.Rooms.AsNoTracking()
                .Include(room => room.Controller)
                .ThenInclude(controller => controller!.JoinMappings)
                .Include(room => room.Cameras)
                .OrderBy(room => room.Name)
                .ToListAsync(cancellationToken);
            // 先取版本再读快照：若期间有推送，客户端看到的版本会落后于最新事件，
            // 下一次事件即可触发跳号校准，而不是误以为状态连续。
            var roomStateVersions = rooms.ToDictionary(
                room => room.Id,
                room => stateStore.GetRoomVersion(room.Id));

            // 楼栋排序用于前端按配置顺序展示；未配置排序的旧数据排在最后。
            var buildingSortOrders = await db.Buildings.AsNoTracking()
                .ToDictionaryAsync(building => building.Name, building => building.SortOrder, cancellationToken);
            var controllerIds = rooms.Where(room => room.Controller is not null)
                .Select(room => room.Controller!.Id)
                .ToArray();
            // 列表只返回数字量快照，按 ControllerId:JoinNumber 建索引以避免逐点查询。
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

            return Results.Ok(rooms.Select(room =>
            {
                // 密码从不下发；RTSP 地址与摄像头用户名仅管理员配置页需要，其他角色不下发。
                var cameras = ReadRoomCameras(room, isAdmin);
                return new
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
                    // Cameras 返回教室内全部摄像头；Camera 保留为首个摄像头以兼容旧版客户端。
                    Cameras = cameras,
                    Camera = cameras.Count == 0
                    ? null
                    : new RoomCameraResponse(
                        cameras[0].Id,
                        cameras[0].Name,
                        cameras[0].CameraRtspUrl,
                        cameras[0].CameraUsername,
                        $"/api/rooms/{room.Id}/camera/whep"),
                    Controller = room.Controller is null ? null : new
                    {
                        room.Controller.Id,
                        room.Controller.Name,
                        room.Controller.AdapterType,
                        Host = isAdmin ? room.Controller.Host : string.Empty,
                        Port = isAdmin ? room.Controller.Port : 0,
                        Ipid = isAdmin ? room.Controller.Ipid : 0,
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
                };
            }));
        });

        // GET /api/rooms/{roomId}/state：已登录用户获取单房间状态快照（实时事件跳号或重连后按版本补齐），教室不存在返回 404。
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

            // 未接入中控的教室仍返回版本信息，controller 为 null。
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

        // POST /api/rooms：管理员新建教室；校验名称与楼栋/楼层存在且同位置不重名，返回 201。
        api.MapPost("/rooms", async (
            CreateRoomRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (name, building, floor) = EndpointValidation.NormalizeRoom(request);
            await EndpointValidation.EnsureLocationAsync(db, building, floor, cancellationToken);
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

        // PUT /api/rooms/{roomId}：管理员更新教室名称与位置；校验版本号与重名，成功返回 204。
        api.MapPut("/rooms/{roomId:guid}", async (
            Guid roomId,
            CreateRoomRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var (name, building, floor) = EndpointValidation.NormalizeRoom(request);
            await EndpointValidation.EnsureLocationAsync(db, building, floor, cancellationToken);
            var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            EndpointValidation.EnsureVersion(room.Version, request.Version);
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

        // DELETE /api/rooms/{roomId}：管理员删除教室；在媒体互斥区内迁移录像到回收站、删除 MediaMTX 路径并清理中控依赖，成功返回 204。
        api.MapDelete("/rooms/{roomId:guid}", async (
            Guid roomId,
            int? version,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            MediaMtxClient mediaMtx,
            IMediaService recordingService,
            MediaOperationCoordinator mediaCoordinator,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            return await mediaCoordinator.RunExclusiveAsync(async () =>
            {
                var room = await db.Rooms.Include(item => item.Controller)
                    .Include(item => item.Cameras)
                    .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                    ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
                EndpointValidation.EnsureVersion(room.Version, version);
                // 录像文件先进入回收站，再删除 MediaMTX 路径与关联任务，避免删除过程中仍在写盘。
                await recordingService.TrashRoomsAsync([room.Id], cancellationToken);
                if (room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0 || room.Cameras.Count > 0)
                    await mediaMtx.RemovePathAsync(room.Id, cancellationToken);
                foreach (var camera in room.Cameras)
                    await mediaMtx.RemovePathAsync(room.Id, cancellationToken, camera.Id);
                if (room.Controller is { } controller)
                    await ControllerEndpointSupport.DeleteControllerDependentsAsync(
                        db, scheduleService, manualTaskService, controller.Id, cancellationToken);

                db.Rooms.Remove(room);
                await db.SaveChangesAsync(cancellationToken);
                configNotifier.Notify();
                return Results.NoContent();
            }, cancellationToken);
        }).RequireAuthorization("AdminOnly");

        // POST /api/rooms/{roomId}/cameras：管理员为教室新增一路网络摄像头并注册 MediaMTX 路径，返回 201。
        api.MapPost("/rooms/{roomId:guid}/cameras", async (
            Guid roomId,
            SaveRoomCameraRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.Include(item => item.Cameras)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.Cameras.Count >= Limits.MaxRoomCameras)
            {
                throw new ArgumentException($"单个教室最多接入 {Limits.MaxRoomCameras} 路摄像头。");
            }
            if (string.IsNullOrWhiteSpace(request.RtspUrl))
            {
                throw new ArgumentException("添加摄像头时必须填写 RTSP 地址。");
            }
            var name = RoomCameraConfig.NormalizeName(request.Name, $"教室「{room.Name}」");
            if (room.Cameras.Any(camera => string.Equals(camera.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ConflictException($"教室「{room.Name}」已存在摄像头「{name}」，请使用其他名称。");
            }

            var camera = new RoomCamera
            {
                RoomId = room.Id,
                Name = name,
                SortOrder = RoomCameraResolver.NextSortOrder(room)
            };
            RoomCameraConfig.ApplyRtsp(camera, request.RtspUrl, request.Username, request.Password,
                secretProtector, $"教室「{room.Name}」摄像头「{name}」");
            await mediaMtx.SetPathAsync(room.Id, camera.RtspUrl, camera.Username,
                secretProtector.Unprotect(camera.Password), cancellationToken, camera.Id);
            db.RoomCameras.Add(camera);
            room.Cameras.Add(camera);
            RoomCameraResolver.SyncLegacy(room);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/rooms/{room.Id}/cameras/{camera.Id}", new RoomCameraResponse(
                camera.Id, camera.Name, camera.RtspUrl, camera.Username,
                $"/api/rooms/{room.Id}/cameras/{camera.Id}/whep"));
        }).RequireAuthorization("AdminOnly");

        // PUT /api/rooms/{roomId}/cameras/{cameraId}：管理员更新指定摄像头配置并同步 MediaMTX 路径，返回 204。
        api.MapPut("/rooms/{roomId:guid}/cameras/{cameraId:guid}", async (
            Guid roomId,
            Guid cameraId,
            SaveRoomCameraRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            var (room, camera) = await RoomCameraResolver.FindAsync(
                db, roomId, cameraId, tracking: true, cancellationToken);
            var name = request.Name is null
                ? camera.Name
                : RoomCameraConfig.NormalizeName(request.Name, $"教室「{room.Name}」");
            if (room.Cameras.Any(item => item.Id != camera.Id &&
                    string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ConflictException($"教室「{room.Name}」已存在摄像头「{name}」，请使用其他名称。");
            }
            if (string.IsNullOrWhiteSpace(request.RtspUrl))
            {
                throw new ArgumentException("摄像头 RTSP 地址不能为空；如需删除请使用删除操作。");
            }
            camera.Name = name;
            RoomCameraConfig.ApplyRtsp(camera, request.RtspUrl, request.Username, request.Password,
                secretProtector, $"教室「{room.Name}」摄像头「{name}」");
            await mediaMtx.SetPathAsync(room.Id, camera.RtspUrl, camera.Username,
                secretProtector.Unprotect(camera.Password), cancellationToken, camera.Id);
            RoomCameraResolver.SyncLegacy(room);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // DELETE /api/rooms/{roomId}/cameras/{cameraId}：管理员删除指定摄像头并删除 MediaMTX 路径，返回 204。
        api.MapDelete("/rooms/{roomId:guid}/cameras/{cameraId:guid}", async (
            Guid roomId,
            Guid cameraId,
            ControlDbContext db,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            var (room, camera) = await RoomCameraResolver.FindAsync(
                db, roomId, cameraId, tracking: true, cancellationToken);
            await mediaMtx.RemovePathAsync(room.Id, cancellationToken, camera.Id);
            db.RoomCameras.Remove(camera);
            room.Cameras.Remove(camera);
            RoomCameraResolver.SyncLegacy(room);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // PUT /api/rooms/{roomId}/camera：兼容旧版单摄像头配置入口，写入首个摄像头并镜像旧字段，返回 204。
        api.MapPut("/rooms/{roomId:guid}/camera", async (
            Guid roomId,
            SaveRoomCameraRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.Include(item => item.Cameras)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            var camera = RoomCameraResolver.First(room);
            if (camera is null)
            {
                if (string.IsNullOrWhiteSpace(request.RtspUrl))
                {
                    // 未配置摄像头时提交空地址保持幂等成功。
                    RoomCameraConfig.MirrorToLegacy(room, null);
                    await db.SaveChangesAsync(cancellationToken);
                    return Results.NoContent();
                }
                camera = new RoomCamera { RoomId = room.Id, Name = "摄像头 1", SortOrder = 0 };
                room.Cameras.Add(camera);
                db.RoomCameras.Add(camera);
            }
            var wasConfigured = camera.RtspUrl.Length > 0 || camera.Host.Length > 0;
            RoomCameraConfig.ApplyRtsp(
                camera,
                request.RtspUrl,
                request.Username,
                request.Password,
                secretProtector,
                subject: string.Empty);
            // 清空 RTSP 地址表示删除该摄像头；已配置过则同步删除旧的 MediaMTX 路径。
            if (camera.RtspUrl.Length == 0)
            {
                db.RoomCameras.Remove(camera);
                room.Cameras.Remove(camera);
                if (wasConfigured)
                {
                    await mediaMtx.RemovePathAsync(room.Id, cancellationToken);
                }
            }
            else
            {
                await mediaMtx.SetPathAsync(
                    room.Id,
                    camera.RtspUrl,
                    camera.Username,
                    secretProtector.Unprotect(camera.Password),
                    cancellationToken);
            }
            RoomCameraResolver.SyncLegacy(room);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // GET /api/rooms/{roomId}/camera/ptz-capability：操作员/管理员探测教室首个摄像头是否支持 PTZ；未配置摄像头返回 404，响应禁止缓存。
        api.MapGet("/rooms/{roomId:guid}/camera/ptz-capability", async (
            Guid roomId,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CameraPtzClient ptzClient,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.AsNoTracking().Include(item => item.Cameras)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (!RoomCameraResolver.HasAnyCamera(room))
            {
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            var camera = RoomCameraResolver.First(room);
            var supportsPtz = await ptzClient.SupportsPtzAsync(
                RoomCameraResolver.ResolveHost(room, camera),
                RoomCameraResolver.ResolveRtspUrl(room, camera),
                RoomCameraResolver.ResolveChannel(room, camera),
                RoomCameraResolver.ResolveUsername(room, camera),
                secretProtector.Unprotect(RoomCameraResolver.ResolvePassword(room, camera)),
                cancellationToken);
            return Results.Ok(new { supportsPtz });
        })
            .WithDescription("优先检测 ONVIF PTZ，失败或不支持时尝试海康 ISAPI PTZ。")
            .RequireAuthorization("OperatorOrAdmin");

        // GET /api/rooms/{roomId}/cameras/{cameraId}/ptz-capability：探测指定摄像头是否支持 PTZ。
        api.MapGet("/rooms/{roomId:guid}/cameras/{cameraId:guid}/ptz-capability", async (
            Guid roomId,
            Guid cameraId,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CameraPtzClient ptzClient,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var (room, camera) = await RoomCameraResolver.FindAsync(
                db, roomId, cameraId, tracking: false, cancellationToken);
            httpContext.Response.Headers.CacheControl = "no-store";
            var supportsPtz = await ptzClient.SupportsPtzAsync(
                RoomCameraResolver.ResolveHost(room, camera),
                RoomCameraResolver.ResolveRtspUrl(room, camera),
                RoomCameraResolver.ResolveChannel(room, camera),
                RoomCameraResolver.ResolveUsername(room, camera),
                secretProtector.Unprotect(RoomCameraResolver.ResolvePassword(room, camera)),
                cancellationToken);
            return Results.Ok(new { supportsPtz });
        })
            .WithDescription("优先检测 ONVIF PTZ，失败或不支持时尝试海康 ISAPI PTZ。")
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/camera/ptz：操作员/管理员控制教室首个摄像头云台移动/停止。
        api.MapPost("/rooms/{roomId:guid}/camera/ptz", async (
            Guid roomId,
            CameraPtzRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CameraPtzClient ptzClient,
            CancellationToken cancellationToken) =>
        {
            var room = await db.Rooms.AsNoTracking().Include(item => item.Cameras)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (!RoomCameraResolver.HasAnyCamera(room))
            {
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            }
            return await ExecuteCameraMoveAsync(
                room, RoomCameraResolver.First(room), request, secretProtector, ptzClient, cancellationToken);
        })
            .WithDescription("通过已检测到的 ONVIF 或海康 ISAPI PTZ 连续移动摄像头或停止移动。")
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/cameras/{cameraId}/ptz：操作员/管理员控制指定摄像头云台移动/停止。
        api.MapPost("/rooms/{roomId:guid}/cameras/{cameraId:guid}/ptz", async (
            Guid roomId,
            Guid cameraId,
            CameraPtzRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CameraPtzClient ptzClient,
            CancellationToken cancellationToken) =>
        {
            var (room, camera) = await RoomCameraResolver.FindAsync(
                db, roomId, cameraId, tracking: false, cancellationToken);
            return await ExecuteCameraMoveAsync(room, camera, request, secretProtector, ptzClient, cancellationToken);
        })
            .WithDescription("通过已检测到的 ONVIF 或海康 ISAPI PTZ 连续移动指定摄像头或停止移动。")
            .RequireAuthorization("OperatorOrAdmin");

        // PUT /api/rooms/{roomId}/camera/ptz/presets/{presetId}：操作员/管理员把首个摄像头当前位置保存到 1–6 号预置位，返回 204。
        api.MapPut("/rooms/{roomId:guid}/camera/ptz/presets/{presetId:int}", async (
            Guid roomId, int presetId, ControlDbContext db, ICameraSecretProtector protector,
            CameraPtzClient ptzClient, CancellationToken cancellationToken) =>
            await ExecuteCameraPresetAsync(roomId, null, presetId, true, db, protector, ptzClient, cancellationToken))
            .WithDescription("将摄像头当前位置保存到 1–6 号预置位。")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall：操作员/管理员调用首个摄像头 1–6 号预置位，返回 204。
        api.MapPost("/rooms/{roomId:guid}/camera/ptz/presets/{presetId:int}/recall", async (
            Guid roomId, int presetId, ControlDbContext db, ICameraSecretProtector protector,
            CameraPtzClient ptzClient, CancellationToken cancellationToken) =>
            await ExecuteCameraPresetAsync(roomId, null, presetId, false, db, protector, ptzClient, cancellationToken))
            .WithDescription("调用摄像头的 1–6 号预置位。")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization("OperatorOrAdmin");

        // PUT /api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}：保存指定摄像头预置位。
        api.MapPut("/rooms/{roomId:guid}/cameras/{cameraId:guid}/ptz/presets/{presetId:int}", async (
            Guid roomId, Guid cameraId, int presetId, ControlDbContext db, ICameraSecretProtector protector,
            CameraPtzClient ptzClient, CancellationToken cancellationToken) =>
            await ExecuteCameraPresetAsync(roomId, cameraId, presetId, true, db, protector, ptzClient, cancellationToken))
            .WithDescription("将指定摄像头当前位置保存到 1–6 号预置位。")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}/recall：调用指定摄像头预置位。
        api.MapPost("/rooms/{roomId:guid}/cameras/{cameraId:guid}/ptz/presets/{presetId:int}/recall", async (
            Guid roomId, Guid cameraId, int presetId, ControlDbContext db, ICameraSecretProtector protector,
            CameraPtzClient ptzClient, CancellationToken cancellationToken) =>
            await ExecuteCameraPresetAsync(roomId, cameraId, presetId, false, db, protector, ptzClient, cancellationToken))
            .WithDescription("调用指定摄像头的 1–6 号预置位。")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization("OperatorOrAdmin");

        // GET /api/camera/recording-rooms：已登录用户查询当前正在录像的教室 Id 列表。
        api.MapGet("/camera/recording-rooms", async (
            IMediaService recordings,
            CancellationToken cancellationToken) =>
            Results.Ok(await recordings.GetRecordingRoomIdsAsync(cancellationToken)))
            .WithDescription("查询当前正在录像的教室 ID。")
            .Produces<Guid[]>();

        // GET /api/camera/recordings：操作员/管理员按楼栋、楼层、教室与时间区间筛选录像，按角色限制可访问范围。
        api.MapGet("/camera/recordings", async (
            string? building,
            string? floor,
            Guid? roomId,
            DateTimeOffset? startUtc,
            DateTimeOffset? endUtc,
            ClaimsPrincipal user,
            IMediaService recordings,
            CancellationToken cancellationToken) =>
            Results.Ok(await recordings.ListAsync(building, floor, roomId, startUtc, endUtc, RecordingAccessFor(user), cancellationToken)))
            .WithDescription("按楼栋、楼层、教室或录像开始时间查询；startUtc 包含、endUtc 不包含。")
            .Produces<IReadOnlyList<CameraRecordingListItemResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireAuthorization("OperatorOrAdmin");

        // GET /api/camera/recordings/trash：操作员/管理员查看回收站；操作员可见全部但仅能恢复自己删除的录像。
        api.MapGet("/camera/recordings/trash", async (ClaimsPrincipal user, IMediaService recordings, CancellationToken cancellationToken) =>
            Results.Ok(await recordings.ListTrashAsync(RecordingAccessFor(user), cancellationToken)))
            .WithSummary("查询录像回收站")
            .WithDescription("操作员可查看全部记录，但只能恢复自己删除的录像。")
            .Produces<IReadOnlyList<TrashedRecordingSegmentResponse>>()
            .RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/camera/recordings/trash：管理员永久清空回收站；失败或中断时可能已删除部分文件。
        api.MapDelete("/camera/recordings/trash", async (IMediaService recordings, CancellationToken cancellationToken) =>
        {
            await recordings.ClearTrashAsync(cancellationToken);
            return TypedResults.NoContent();
        }).WithSummary("清空录像回收站")
            .WithDescription("永久删除回收站中的所有录像；失败或中断时部分文件可能已删除。")
            .Produces(StatusCodes.Status204NoContent)
            .RequireAuthorization("AdminOnly");

        // GET /api/camera/recordings/trash/settings：管理员查询回收站保留天数。
        api.MapGet("/camera/recordings/trash/settings", async (IMediaService recordings, CancellationToken cancellationToken) =>
            Results.Ok(new RecordingTrashSettingsResponse(await recordings.GetTrashRetentionDaysAsync(cancellationToken))))
            .WithSummary("查询录像回收站保留天数")
            .Produces<RecordingTrashSettingsResponse>()
            .RequireAuthorization("AdminOnly");

        // PUT /api/camera/recordings/trash/settings：管理员更新回收站保留天数；非法天数由服务层拒绝并返回 400。
        api.MapPut("/camera/recordings/trash/settings", async (
            UpdateRecordingTrashSettingsRequest request, IMediaService recordings, CancellationToken cancellationToken) =>
        {
            await recordings.SetTrashRetentionDaysAsync(request.RetentionDays, cancellationToken);
            return Results.Ok(new RecordingTrashSettingsResponse(request.RetentionDays));
        }).WithSummary("更新录像回收站保留天数").Produces<RecordingTrashSettingsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest).RequireAuthorization("AdminOnly");

        // GET /api/camera/recordings/trash/{trashId}：管理员下载回收站录像，支持 Range 且禁止缓存，单独限流。
        api.MapGet("/camera/recordings/trash/{trashId:guid}", async (
            Guid trashId, IMediaService recordings, HttpContext context, CancellationToken cancellationToken) =>
        {
            var file = await recordings.OpenTrashDownloadAsync(trashId, cancellationToken);
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(file.Content, "video/mp4", file.FileName, enableRangeProcessing: true);
        }).WithSummary("下载回收站录像").RequireRateLimiting("recording").RequireAuthorization("AdminOnly");

        // POST /api/camera/recordings/trash/{trashId}/restore：管理员可恢复任意录像，操作员仅可恢复本人删除的录像，否则返回 403。
        api.MapPost("/camera/recordings/trash/{trashId:guid}/restore", async (
            Guid trashId, ClaimsPrincipal user, IMediaService recordings, CancellationToken cancellationToken) =>
        {
            return await recordings.RestoreTrashAsync(trashId, RecordingAccessFor(user), cancellationToken)
                ? Results.NoContent() : Results.Forbid();
        }).WithSummary("恢复回收站录像").WithDescription("管理员可恢复所有录像；操作员仅可恢复自己删除的录像。")
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status403Forbidden)
            .RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/camera/recordings/trash/{trashId}：管理员永久删除单条回收站录像。
        api.MapDelete("/camera/recordings/trash/{trashId:guid}", async (
            Guid trashId, IMediaService recordings, CancellationToken cancellationToken) =>
        {
            await recordings.DeleteTrashAsync(trashId, cancellationToken);
            return Results.NoContent();
        }).WithSummary("永久删除回收站录像").RequireAuthorization("AdminOnly");

        // GET /api/rooms/{roomId}/camera/recordings：操作员/管理员查询教室摄像头当前录制状态与片段列表。
        api.MapGet("/rooms/{roomId:guid}/camera/recordings", async (
            Guid roomId,
            IMediaService recordings,
            CancellationToken cancellationToken) =>
            Results.Ok(await recordings.GetStatusAsync(roomId, cancellationToken)))
            .WithDescription("查询教室摄像头的录制状态和录像片段。")
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/camera/recordings/start：操作员/管理员开始手动录像，并记录发起人用于后续归属校验；重复启动返回 409。
        api.MapPost("/rooms/{roomId:guid}/camera/recordings/start", async (
            Guid roomId,
            HttpContext httpContext,
            IMediaService recordings,
            MediaMtxRelayTokenStore relayTokens,
            CancellationToken cancellationToken) =>
        {
            var actor = httpContext.User.Identity?.Name ?? "unknown";
            var relayToken = relayTokens.Issue(roomId);
            return Results.Ok(await recordings.StartAsync(
                roomId, actor, RecordingAccessFor(httpContext.User).UserId, relayToken, cancellationToken));
        })
            .WithDescription("开始手动录像。")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/cameras/{cameraId}/recordings/start：从指定摄像头开始教室手动录像。
        api.MapPost("/rooms/{roomId:guid}/cameras/{cameraId:guid}/recordings/start", async (
            Guid roomId,
            Guid cameraId,
            HttpContext httpContext,
            IMediaService recordings,
            MediaMtxRelayTokenStore relayTokens,
            CancellationToken cancellationToken) =>
        {
            var actor = httpContext.User.Identity?.Name ?? "unknown";
            var relayToken = relayTokens.Issue(roomId);
            return Results.Ok(await recordings.StartAsync(
                roomId, actor, RecordingAccessFor(httpContext.User).UserId, relayToken, cancellationToken, cameraId));
        })
            .WithDescription("从指定摄像头开始手动录像。")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/camera/recordings/stop：操作员/管理员停止自己发起的录像或由管理员停止任意录像；无权限返回 403。
        api.MapPost("/rooms/{roomId:guid}/camera/recordings/stop", async (
            Guid roomId,
            ClaimsPrincipal user,
            IMediaService recordings,
            CancellationToken cancellationToken) =>
        {
            var status = await recordings.StopAsync(roomId, RecordingAccessFor(user), cancellationToken);
            return status is null ? Results.Forbid() : Results.Ok(status);
        })
            .WithDescription("停止手动录像并落盘已录制片段。")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization("OperatorOrAdmin");

        // GET /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}：操作员/管理员下载片段；preview=true 时内联预览，支持 Range 且禁止缓存。
        api.MapGet("/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}/{segmentId:guid}", async (
            Guid roomId,
            Guid recordingId,
            Guid segmentId,
            bool? preview,
            IMediaService recordings,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var resolved = await recordings.OpenDownloadAsync(
                roomId,
                recordingId,
                segmentId,
                preview == true,
                cancellationToken);
            httpContext.Response.Headers.CacheControl = "private, no-store";
            // 预览不提供文件名以触发浏览器内联播放，下载则附带文件名。
            return preview == true
                ? Results.File(resolved.Content, "video/mp4", enableRangeProcessing: true)
                : Results.File(resolved.Content, "video/mp4", resolved.FileName, enableRangeProcessing: true);
        })
            .WithDescription("下载指定录像片段；preview=true 时以内联方式预览。支持 HTTP Range。")
            .RequireRateLimiting("recording")
            .RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}：操作员/管理员把单片段移入回收站；无权限返回 403，正在录制的会话返回 409。
        api.MapDelete("/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}/{segmentId:guid}", async (
            Guid roomId,
            Guid recordingId,
            Guid segmentId,
            ClaimsPrincipal user,
            IMediaService recordings,
            CancellationToken cancellationToken) =>
        {
            return await recordings.DeleteSegmentAsync(roomId, recordingId, segmentId, RecordingAccessFor(user), cancellationToken)
                ? Results.NoContent() : Results.Forbid();
        })
            .WithSummary("删除单个录像片段")
            .WithDescription("将指定片段移入回收站，保留同一会话中的其他片段。操作员只能删除自己的录像，正在录制的会话不可删除片段。")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}：管理员删除整个录像会话并移入回收站；onlyIfEmpty=true 时仅删除空会话。
        api.MapDelete("/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}", async (
            Guid roomId,
            Guid recordingId,
            bool? onlyIfEmpty,
            ClaimsPrincipal user,
            IMediaService recordings,
            CancellationToken cancellationToken) =>
        {
            await recordings.DeleteAsync(roomId, recordingId, onlyIfEmpty == true, RecordingAccessFor(user).UserId, cancellationToken);
            return Results.NoContent();
        })
            .WithDescription("删除录像会话并将文件移入回收站；onlyIfEmpty=true 时仅删除空记录。")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization("AdminOnly");

        // 旧版 302 跳转端点会把可重放播放令牌暴露在浏览器地址与代理日志中，已由同源 WHEP 代理取代。
        api.MapCameraWhepEndpoints();

        return api;
    }

    /// <summary>由当前登录用户构造录像访问上下文：用户 Id 用于归属判断，管理员标记决定是否可越过归属限制。</summary>
    private static RecordingAccess RecordingAccessFor(ClaimsPrincipal user) =>
        new(Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), user.IsInRole(UserRoleExtensions.AdminName));

    /// <summary>执行摄像头预置位保存或调用：校验编号 1–6、教室与摄像头配置存在，再解密凭据调用 PTZ 客户端。</summary>
    /// <exception cref="ArgumentException"><paramref name="presetId"/> 不在 1–6 之间或摄像头不支持预置位。</exception>
    /// <exception cref="KeyNotFoundException">教室或摄像头配置不存在。</exception>
    /// <exception cref="CameraUnavailableException">摄像头不可达、认证失败或返回无效响应。</exception>
    private static async Task<IResult> ExecuteCameraPresetAsync(Guid roomId, Guid? cameraId, int presetId, bool save,
        ControlDbContext db, ICameraSecretProtector protector, CameraPtzClient ptzClient,
        CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentException("预置位编号必须为 1–6。");
        var (room, camera) = await ResolveCameraForPtzAsync(db, roomId, cameraId, cancellationToken);
        await ptzClient.PresetAsync(
            RoomCameraResolver.ResolveHost(room, camera),
            RoomCameraResolver.ResolveRtspUrl(room, camera),
            RoomCameraResolver.ResolveChannel(room, camera),
            RoomCameraResolver.ResolveUsername(room, camera),
            protector.Unprotect(RoomCameraResolver.ResolvePassword(room, camera)),
            room.Name,
            presetId, save, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>执行云台移动或停止：校验方向与 PTZ 能力，不支持时停止请求静默成功。</summary>
    private static async Task<IResult> ExecuteCameraMoveAsync(
        Room room,
        RoomCamera? camera,
        CameraPtzRequest request,
        ICameraSecretProtector secretProtector,
        CameraPtzClient ptzClient,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.Direction))
        {
            throw new ArgumentException("摄像头 PTZ 移动方向无效。");
        }
        var host = RoomCameraResolver.ResolveHost(room, camera);
        var rtspUrl = RoomCameraResolver.ResolveRtspUrl(room, camera);
        var channel = RoomCameraResolver.ResolveChannel(room, camera);
        var username = RoomCameraResolver.ResolveUsername(room, camera);
        // 密码以加密形式落库，仅在调用摄像头前解密。
        var password = secretProtector.Unprotect(RoomCameraResolver.ResolvePassword(room, camera));
        var supportsPtz = await ptzClient.SupportsPtzAsync(
            host, rtspUrl, channel, username, password, cancellationToken);
        if (request.Moving && !supportsPtz)
        {
            throw new ArgumentException("该摄像头未检测到支持的 PTZ 能力。");
        }
        if (!supportsPtz)
        {
            return Results.NoContent();
        }
        await ptzClient.MoveAsync(
            host, rtspUrl, channel, username, password,
            request.Direction, request.Moving, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>解析 PTZ 操作目标：指定 cameraId 时精确查找，否则取教室首个摄像头或旧字段兼容。</summary>
    private static async Task<(Room Room, RoomCamera? Camera)> ResolveCameraForPtzAsync(
        ControlDbContext db, Guid roomId, Guid? cameraId, CancellationToken cancellationToken)
    {
        if (cameraId is { } id)
        {
            var (room, camera) = await RoomCameraResolver.FindAsync(
                db, roomId, id, tracking: false, cancellationToken);
            return (room, camera);
        }
        var legacyRoom = await db.Rooms.AsNoTracking().Include(item => item.Cameras)
            .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
            ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
        if (!RoomCameraResolver.HasAnyCamera(legacyRoom))
            throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
        return (legacyRoom, RoomCameraResolver.First(legacyRoom));
    }

    /// <summary>把教室摄像头实体映射为列表响应；旧版仅在传统字段中配置时返回兼容视图。</summary>
    private static IReadOnlyList<RoomCameraResponse> ReadRoomCameras(Room room, bool isAdmin)
    {
        var cameras = RoomCameraResolver.Ordered(room);
        if (cameras.Count == 0)
        {
            if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
                return [];
            var legacyUrl = room.CameraRtspUrl.Length > 0
                ? room.CameraRtspUrl
                : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream);
            return
            [
                new RoomCameraResponse(
                    Guid.Empty,
                    "摄像头 1",
                    isAdmin ? legacyUrl : string.Empty,
                    isAdmin ? room.CameraUsername : string.Empty,
                    $"/api/rooms/{room.Id}/camera/whep")
            ];
        }
        return cameras.Select(camera => new RoomCameraResponse(
            camera.Id,
            camera.Name,
            isAdmin ? camera.RtspUrl : string.Empty,
            isAdmin ? camera.Username : string.Empty,
            $"/api/rooms/{room.Id}/cameras/{camera.Id}/whep")).ToList();
    }
}
