using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.WebUtilities;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Room Endpoints相关的 HTTP API。</summary>
internal static class RoomEndpoints
{
    /// <summary>注册Room Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapRoomEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/rooms", async (
            ControlDbContext db,
            ControllerStateStore stateStore,
            CancellationToken cancellationToken) =>
        {
            // rooms：保存rooms值。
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

            // buildingSortOrders：保存building Sort Orders值。
            var buildingSortOrders = await db.Buildings.AsNoTracking()
                .ToDictionaryAsync(building => building.Name, building => building.SortOrder, cancellationToken);
            // controllerIds：保存controller Ids值。
            var controllerIds = rooms.Where(room => room.Controller is not null)
                .Select(room => room.Controller!.Id)
                .ToArray();
            // snapshots：保存snapshots值。
            var snapshots = await db.JoinSnapshots.AsNoTracking()
                .Where(snapshot =>
                    controllerIds.Contains(snapshot.ControllerId) &&
                    snapshot.Kind == JoinKind.Digital)
                .ToDictionaryAsync(
                    snapshot => $"{snapshot.ControllerId}:{snapshot.JoinNumber}",
                    cancellationToken);

            JoinStateSnapshotResponse ReadSnapshot(Guid controllerId, int joinNumber)
            {
                // snapshot：保存snapshot值。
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
                // 摄像头只返回 RTSP 地址与 MediaMTX 播放地址，密码不出网。
                Camera = room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0
                    ? null
                    : new
                    {
                        CameraRtspUrl = room.CameraRtspUrl.Length > 0
                            ? room.CameraRtspUrl
                            : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream),
                        room.CameraUsername,
                        CameraWebRtcUrl = $"/api/rooms/{room.Id}/camera/webrtc"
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
            // room：异步操作返回的 当前关联的教室。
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

            // snapshots：保存snapshots值。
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

            // room：新创建的 当前关联的教室。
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
            // room：异步操作返回的 当前关联的教室。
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
            MediaMtxClient mediaMtx,
            CameraRecordingService recordingService,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            return await recordingService.RunExclusiveAsync(async () =>
            {
                // room：异步操作返回的 当前关联的教室。
                var room = await db.Rooms.Include(item => item.Controller)
                    .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                    ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
                EndpointHelpers.EnsureVersion(room.Version, version);
                await recordingService.TrashRoomsAsync(db, [room.Id], cancellationToken);
                if (room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0)
                    await mediaMtx.RemovePathAsync(room.Id, cancellationToken);
                if (room.Controller is { } controller)
                    await EndpointHelpers.DeleteControllerDependentsAsync(
                        db, scheduleService, manualTaskService, controller.Id, cancellationToken);

                db.Rooms.Remove(room);
                await db.SaveChangesAsync(cancellationToken);
                configNotifier.Notify();
                return Results.NoContent();
            }, cancellationToken);
        }).RequireAuthorization("AdminOnly");

        // 网络摄像头：保存 RTSP 源并注册到 MediaMTX，浏览器通过 WebRTC 播放。
        api.MapPut("/rooms/{roomId:guid}/camera", async (
            Guid roomId,
            SaveRoomCameraRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            // room：异步操作返回的 当前关联的教室。
            var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            // wasConfigured：保存was Configured值。
            var wasConfigured = room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0;
            RoomCameraConfig.ApplyRtsp(
                room,
                request.RtspUrl,
                request.Username,
                request.Password,
                secretProtector,
                subject: string.Empty);
            if (room.CameraRtspUrl.Length == 0)
            {
                if (wasConfigured)
                {
                    await mediaMtx.RemovePathAsync(room.Id, cancellationToken);
                }
            }
            else
            {
                await mediaMtx.SetPathAsync(
                    room.Id,
                    room.CameraRtspUrl,
                    room.CameraUsername,
                    secretProtector.Unprotect(room.CameraPassword),
                    cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapGet("/rooms/{roomId:guid}/camera/ptz-capability", async (
            Guid roomId,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CameraPtzClient ptzClient,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            // room：异步操作返回的 当前关联的教室。
            var room = await db.Rooms.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
            {
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            // supportsPtz：保存supports Ptz值。
            var supportsPtz = await ptzClient.SupportsPtzAsync(
                room.CameraHost,
                room.CameraRtspUrl,
                room.CameraChannel,
                room.CameraUsername,
                secretProtector.Unprotect(room.CameraPassword),
                cancellationToken);
            return Results.Ok(new { supportsPtz });
        })
            .WithDescription("优先检测 ONVIF PTZ，失败或不支持时尝试海康 ISAPI PTZ。")
            .RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/rooms/{roomId:guid}/camera/ptz", async (
            Guid roomId,
            CameraPtzRequest request,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            CameraPtzClient ptzClient,
            CancellationToken cancellationToken) =>
        {
            // room：异步操作返回的 当前关联的教室。
            var room = await db.Rooms.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
            {
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            }
            if (!Enum.IsDefined(request.Direction))
            {
                throw new ArgumentException("摄像头 PTZ 移动方向无效。");
            }

            // password：保存password值。
            var password = secretProtector.Unprotect(room.CameraPassword);
            // supportsPtz：保存supports Ptz值。
            var supportsPtz = await ptzClient.SupportsPtzAsync(
                room.CameraHost,
                room.CameraRtspUrl,
                room.CameraChannel,
                room.CameraUsername,
                password,
                cancellationToken);
            if (request.Moving && !supportsPtz)
            {
                throw new ArgumentException("该摄像头未检测到支持的 PTZ 能力。");
            }
            if (!supportsPtz)
            {
                return Results.NoContent();
            }

            await ptzClient.MoveAsync(
                room.CameraHost,
                room.CameraRtspUrl,
                room.CameraChannel,
                room.CameraUsername,
                password,
                request.Direction,
                request.Moving,
                cancellationToken);
            return Results.NoContent();
        })
            .WithDescription("通过已检测到的 ONVIF 或海康 ISAPI PTZ 连续移动摄像头或停止移动。")
            .RequireAuthorization("OperatorOrAdmin");

        api.MapPut("/rooms/{roomId:guid}/camera/ptz/presets/{presetId:int}", async (
            Guid roomId, int presetId, ControlDbContext db, ICameraSecretProtector protector,
            CameraPtzClient ptzClient, CancellationToken cancellationToken) =>
            await ExecuteCameraPresetAsync(roomId, presetId, true, db, protector, ptzClient, cancellationToken))
            .WithDescription("将摄像头当前位置保存到 1–6 号预置位。")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/rooms/{roomId:guid}/camera/ptz/presets/{presetId:int}/recall", async (
            Guid roomId, int presetId, ControlDbContext db, ICameraSecretProtector protector,
            CameraPtzClient ptzClient, CancellationToken cancellationToken) =>
            await ExecuteCameraPresetAsync(roomId, presetId, false, db, protector, ptzClient, cancellationToken))
            .WithDescription("调用摄像头的 1–6 号预置位。")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireAuthorization("OperatorOrAdmin");

        api.MapGet("/camera/recording-rooms", async (
            ControlDbContext db,
            CancellationToken cancellationToken) =>
            Results.Ok(await db.CameraRecordings.AsNoTracking()
                .Where(recording => recording.Status == CameraRecordingStatus.Recording)
                .Select(recording => recording.RoomId)
                .Distinct()
                .ToArrayAsync(cancellationToken)))
            .WithDescription("查询当前正在录像的教室 ID。")
            .Produces<Guid[]>();

        api.MapGet("/camera/recordings", async (
            string? building,
            string? floor,
            Guid? roomId,
            DateTimeOffset? startUtc,
            DateTimeOffset? endUtc,
            ClaimsPrincipal user,
            CameraRecordingService recordings,
            CancellationToken cancellationToken) =>
            Results.Ok(await recordings.ListAsync(building, floor, roomId, startUtc, endUtc, RecordingAccessFor(user), cancellationToken)))
            .WithDescription("按楼栋、楼层、教室或录像开始时间查询；startUtc 包含、endUtc 不包含。")
            .Produces<IReadOnlyList<CameraRecordingListItemResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RequireAuthorization("OperatorOrAdmin");

        api.MapGet("/camera/recordings/trash", async (ClaimsPrincipal user, CameraRecordingService recordings, CancellationToken cancellationToken) =>
            Results.Ok(await recordings.ListTrashAsync(RecordingAccessFor(user), cancellationToken)))
            .WithSummary("查询录像回收站")
            .WithDescription("操作员可查看全部记录，但只能恢复自己删除的录像。")
            .Produces<IReadOnlyList<TrashedRecordingSegmentResponse>>()
            .RequireAuthorization("OperatorOrAdmin");

        api.MapDelete("/camera/recordings/trash", async (CameraRecordingService recordings, CancellationToken cancellationToken) =>
        {
            await recordings.ClearTrashAsync(cancellationToken);
            return TypedResults.NoContent();
        }).WithSummary("清空录像回收站")
            .WithDescription("永久删除回收站中的所有录像；失败或中断时部分文件可能已删除。")
            .Produces(StatusCodes.Status204NoContent)
            .RequireAuthorization("AdminOnly");

        api.MapGet("/camera/recordings/trash/settings", async (CameraRecordingService recordings, CancellationToken cancellationToken) =>
            Results.Ok(new RecordingTrashSettingsResponse(await recordings.GetTrashRetentionDaysAsync(cancellationToken))))
            .WithSummary("查询录像回收站保留天数")
            .Produces<RecordingTrashSettingsResponse>()
            .RequireAuthorization("AdminOnly");

        api.MapPut("/camera/recordings/trash/settings", async (
            UpdateRecordingTrashSettingsRequest request, CameraRecordingService recordings, CancellationToken cancellationToken) =>
        {
            await recordings.SetTrashRetentionDaysAsync(request.RetentionDays, cancellationToken);
            return Results.Ok(new RecordingTrashSettingsResponse(request.RetentionDays));
        }).WithSummary("更新录像回收站保留天数").Produces<RecordingTrashSettingsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest).RequireAuthorization("AdminOnly");

        api.MapGet("/camera/recordings/trash/{trashId:guid}", async (
            Guid trashId, CameraRecordingService recordings, HttpContext context, CancellationToken cancellationToken) =>
        {
            // file：异步操作返回的 本次读取或写入的文件。
            var file = await recordings.ResolveTrashDownloadAsync(trashId, cancellationToken);
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(file.Path, "video/mp4", file.FileName, enableRangeProcessing: true);
        }).WithSummary("下载回收站录像").RequireRateLimiting("recording").RequireAuthorization("AdminOnly");

        api.MapPost("/camera/recordings/trash/{trashId:guid}/restore", async (
            Guid trashId, ClaimsPrincipal user, CameraRecordingService recordings, CancellationToken cancellationToken) =>
        {
            return await recordings.RestoreTrashAsync(trashId, RecordingAccessFor(user), cancellationToken)
                ? Results.NoContent() : Results.Forbid();
        }).WithSummary("恢复回收站录像").WithDescription("管理员可恢复所有录像；操作员仅可恢复自己删除的录像。")
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status403Forbidden)
            .RequireAuthorization("OperatorOrAdmin");

        api.MapDelete("/camera/recordings/trash/{trashId:guid}", async (
            Guid trashId, CameraRecordingService recordings, CancellationToken cancellationToken) =>
        {
            await recordings.DeleteTrashAsync(trashId, cancellationToken);
            return Results.NoContent();
        }).WithSummary("永久删除回收站录像").RequireAuthorization("AdminOnly");

        api.MapGet("/rooms/{roomId:guid}/camera/recordings", async (
            Guid roomId,
            CameraRecordingService recordings,
            CancellationToken cancellationToken) =>
            Results.Ok(await recordings.GetStatusAsync(roomId, cancellationToken)))
            .WithDescription("查询教室摄像头的录制状态和录像片段。")
            .RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/rooms/{roomId:guid}/camera/recordings/start", async (
            Guid roomId,
            HttpContext httpContext,
            CameraRecordingService recordings,
            CancellationToken cancellationToken) =>
        {
            // actor：保存actor值。
            var actor = httpContext.User.Identity?.Name ?? "unknown";
            return Results.Ok(await recordings.StartAsync(roomId, actor, RecordingAccessFor(httpContext.User).UserId, cancellationToken));
        })
            .WithDescription("开始手动录像。")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/rooms/{roomId:guid}/camera/recordings/stop", async (
            Guid roomId,
            CameraRecordingService recordings,
            CancellationToken cancellationToken) =>
            Results.Ok(await recordings.StopAsync(roomId, cancellationToken)))
            .WithDescription("停止手动录像并落盘已录制片段。")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization("OperatorOrAdmin");

        api.MapGet("/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}/{segmentId:guid}", async (
            Guid roomId,
            Guid recordingId,
            Guid segmentId,
            bool? preview,
            CameraRecordingService recordings,
            RecordingPreviewService previews,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            // resolved：保存resolved值。
            var resolved = await recordings.ResolveDownloadAsync(
                roomId,
                recordingId,
                segmentId,
                cancellationToken);
            httpContext.Response.Headers.CacheControl = "private, no-store";
            // preview：保存preview值。
            return preview == true
                ? Results.File(await previews.OpenAsync(resolved.Path, cancellationToken), "video/mp4", enableRangeProcessing: true)
                : Results.File(resolved.Path, "video/mp4", resolved.FileName, enableRangeProcessing: true);
        })
            .WithDescription("下载指定录像片段；preview=true 时以内联方式预览。支持 HTTP Range。")
            .RequireRateLimiting("recording")
            .RequireAuthorization("OperatorOrAdmin");

        api.MapDelete("/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}/{segmentId:guid}", async (
            Guid roomId,
            Guid recordingId,
            Guid segmentId,
            ClaimsPrincipal user,
            CameraRecordingService recordings,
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

        api.MapDelete("/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}", async (
            Guid roomId,
            Guid recordingId,
            bool? onlyIfEmpty,
            ClaimsPrincipal user,
            CameraRecordingService recordings,
            CancellationToken cancellationToken) =>
        {
            await recordings.DeleteAsync(roomId, recordingId, onlyIfEmpty == true, RecordingAccessFor(user).UserId, cancellationToken);
            return Results.NoContent();
        })
            .WithDescription("删除录像会话并将文件移入回收站；onlyIfEmpty=true 时仅删除空记录。")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireAuthorization("AdminOnly");

        api.MapGet("/rooms/{roomId:guid}/camera/webrtc", async (
            Guid roomId,
            bool? controls,
            ControlDbContext db,
            ICameraSecretProtector secretProtector,
            MediaMtxClient mediaMtx,
            MediaMtxPlaybackTokenStore playbackTokens,
            ClaimsPrincipal user,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            // room：异步操作返回的 当前关联的教室。
            var room = await db.Rooms.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            // rtspUrl：rtsp Url资源地址。
            var rtspUrl = room.CameraRtspUrl.Length > 0
                ? room.CameraRtspUrl
                : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream);
            if (rtspUrl.Length == 0)
            {
                throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
            }

            await mediaMtx.SetPathAsync(
                room.Id,
                rtspUrl,
                room.CameraUsername,
                secretProtector.Unprotect(room.CameraPassword),
                cancellationToken);
            // playbackUrl：playback Url资源地址。
            var playbackUrl = mediaMtx.GetWebRtcUrl(room.Id, httpContext.Request);
            if (controls.HasValue)
            {
                playbackUrl = QueryHelpers.AddQueryString(
                    playbackUrl,
                    "controls",
                    controls.Value ? "true" : "false");
            }
            // userId：user Id唯一标识。
            var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
            // securityStamp：保存security Stamp值。
            var securityStamp = user.FindFirstValue(UserService.SecurityStampClaimType);
            if (!Guid.TryParse(userId, out var parsedUserId) || string.IsNullOrEmpty(securityStamp))
            {
                return Results.Unauthorized();
            }
            // playbackToken：保存令牌。
            var playbackToken = playbackTokens.Issue(room.Id, parsedUserId, securityStamp);
            playbackUrl = QueryHelpers.AddQueryString(playbackUrl, "roomControlToken", playbackToken);
            return Results.Redirect(playbackUrl);
        })
            .Produces(StatusCodes.Status302Found)
            .RequireAuthorization("OperatorOrAdmin");

        // api：保存api值。
        return api;
    }

    /// <summary>执行Recording Access For的具体处理。</summary>
    private static RecordingAccess RecordingAccessFor(ClaimsPrincipal user) =>
        new(Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), user.IsInRole(UserRoleExtensions.AdminName));

    /// <summary>执行执行Camera Preset处理。</summary>
    private static async Task<IResult> ExecuteCameraPresetAsync(Guid roomId, int presetId, bool save,
        ControlDbContext db, ICameraSecretProtector protector, CameraPtzClient ptzClient,
        CancellationToken cancellationToken)
    {
        if (presetId is < 1 or > 6) throw new ArgumentException("预置位编号必须为 1–6。");
        // room：异步操作返回的 当前关联的教室。
        var room = await db.Rooms.AsNoTracking().SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
            ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
        if (room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0)
            throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
        await ptzClient.PresetAsync(room.CameraHost, room.CameraRtspUrl, room.CameraChannel, room.CameraUsername,
            protector.Unprotect(room.CameraPassword), presetId, save, cancellationToken);
        return Results.NoContent();
    }
}
