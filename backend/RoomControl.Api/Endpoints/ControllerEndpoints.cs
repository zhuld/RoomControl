using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>中控设备与 Join 控制点管理接口，涵盖接入配置、状态查询、复制、排序与命令下发。</summary>
internal static class ControllerEndpoints
{
    /// <summary>注册中控设备与控制点相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapControllerEndpoints(this IEndpointRouteBuilder api)
    {
        // 中控类型清单供配置页与教室接入表单使用。
        api.MapGet("/controller-types", () => Results.Ok(ControllerAdapterTypes.All));

        // POST /api/rooms/{roomId}/controller：为教室接入一台中控；每个教室最多一台，保存后通知网关重新应用配置。
        api.MapPost("/rooms/{roomId:guid}/controller", async (
            Guid roomId,
            CreateControllerRequest request,
            ControlDbContext db,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            // 校验并规范化适配器类型、地址、端口与 IPID。
            var adapterType = DefinitionValidation.ValidateController(
                request.AdapterType, request.Host, request.Port, request.Ipid);
            var room = await db.Rooms.Include(item => item.Controller)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.Controller is not null)
            {
                throw new ConflictException("该教室已接入中控，请先删除原有中控。");
            }

            var controller = new Controller { RoomId = roomId, Framing = CipFraming.Raw };
            ControllerEndpointSupport.ApplyControllerDefinition(controller, adapterType, request.Host, request.Port, request.Ipid);
            db.Controllers.Add(controller);
            await db.SaveChangesAsync(cancellationToken);
            configNotifier.Notify();
            return Results.Created($"/api/controllers/{controller.Id}", new
            {
                controller.Id,
                controller.RoomId,
                controller.Name,
                controller.AdapterType,
                controller.Host,
                controller.Port,
                controller.Ipid,
                controller.Enabled
            });
        }).RequireAuthorization("AdminOnly");

        // PUT /api/controllers/{controllerId}：更新连接参数与启用状态；参数变化会触发网关重建连接工作循环。
        api.MapPut("/controllers/{controllerId:guid}", async (
            Guid controllerId,
            UpdateControllerRequest request,
            ControlDbContext db,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            var adapterType = DefinitionValidation.ValidateController(
                request.AdapterType, request.Host, request.Port, request.Ipid);

            var controller = await db.Controllers.SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken)
                ?? throw new KeyNotFoundException("中控不存在，可能已被删除。");
            ControllerEndpointSupport.ApplyControllerDefinition(controller, adapterType, request.Host, request.Port, request.Ipid);
            controller.Enabled = request.Enabled;
            await db.SaveChangesAsync(cancellationToken);
            configNotifier.Notify();
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // DELETE /api/controllers/{controllerId}：删除中控前先清理其 Join 映射关联的定时/手动任务，并删除流量缓存。
        api.MapDelete("/controllers/{controllerId:guid}", async (
            Guid controllerId,
            ControlDbContext db,
            ControllerTrafficMonitor trafficMonitor,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            var controller = await db.Controllers.SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken)
                ?? throw new KeyNotFoundException("中控不存在，可能已被删除。");

            await ControllerEndpointSupport.DeleteControllerDependentsAsync(
                db, scheduleService, manualTaskService, controllerId, cancellationToken);
            db.Controllers.Remove(controller);
            await db.SaveChangesAsync(cancellationToken);
            trafficMonitor.Remove(controllerId);
            configNotifier.Notify();
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // 管理员通讯监视：先返回最近缓存，再通过 SignalR 订阅后续实时报文。
        api.MapGet("/controllers/{controllerId:guid}/traffic", (
            Guid controllerId,
            ControllerTrafficMonitor trafficMonitor) =>
            Results.Ok(trafficMonitor.GetRecent(controllerId)))
            .RequireAuthorization("AdminOnly");

        // 管理员清空通讯数据：清除服务端内存中的 traffic 缓存，使后续打开面板时不再回填历史。
        api.MapDelete("/controllers/{controllerId:guid}/traffic", (
            Guid controllerId,
            ControllerTrafficMonitor trafficMonitor) =>
        {
            trafficMonitor.Remove(controllerId);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // GET /api/controllers/{controllerId}/joins：返回控制点列表，并附带状态 Join 与使能 Join 的最近快照。
        api.MapGet("/controllers/{controllerId:guid}/joins", async (
            Guid controllerId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
            {
                throw new KeyNotFoundException("中控不存在，可能已被删除。");
            }

            var mappings = await db.JoinMappings.AsNoTracking()
                .Where(item => item.ControllerId == controllerId)
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Name)
                .ToListAsync(cancellationToken);
            // 按 (信号类型, Join 号) 索引状态快照；数字 Join 缺省视为 false，模拟/串口缺省为 null。
            var snapshots = await db.JoinSnapshots.AsNoTracking()
                .Where(item => item.ControllerId == controllerId)
                .ToDictionaryAsync(item => (item.Kind, item.JoinNumber), cancellationToken);

            return Results.Ok(mappings.Select(mapping =>
            {
                snapshots.TryGetValue((mapping.Kind, mapping.StateJoinNumber), out var stateSnapshot);
                object? stateValue = mapping.Kind switch
                {
                    JoinKind.Digital => stateSnapshot?.DigitalValue ?? false,
                    JoinKind.Analog => stateSnapshot?.AnalogValue,
                    JoinKind.Serial => stateSnapshot?.SerialValue,
                    _ => throw new InvalidDataException($"Unsupported Join kind {mapping.Kind}.")
                };
                // 只有配置了使能 Join（数字 Join）且已收到上报时才返回 EnableValue，否则为 null。
                object? enableValue = mapping.EnableJoinNumber > 0 &&
                    snapshots.TryGetValue((JoinKind.Digital, mapping.EnableJoinNumber), out var enableSnapshot)
                    ? enableSnapshot.DigitalValue
                    : null;

                return new
                {
                    mapping.Id,
                    mapping.ControllerId,
                    mapping.Name,
                    mapping.Kind,
                    mapping.SendJoinNumber,
                    mapping.StateJoinNumber,
                    mapping.EnableJoinNumber,
                    mapping.ShowConfirmationPopup,
                    mapping.SortOrder,
                    mapping.Version,
                    StateValue = stateValue,
                    StateLastReportedAtUtc = stateSnapshot?.LastReportedAtUtc,
                    EnableValue = enableValue
                };
            }));
        }).RequireAuthorization("AdminOnly");

        // POST /api/controllers/{controllerId}/joins：新增控制点；名称与发送 Join 在同类信号下需唯一，缺省为数字 Join。
        api.MapPost("/controllers/{controllerId:guid}/joins", async (
            Guid controllerId,
            JoinMappingDefinitionRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var kind = request.Kind ?? JoinKind.Digital;
            var trimmedName = DefinitionValidation.ValidateJoin(
                request.Name,
                request.SendJoinNumber,
                request.StateJoinNumber,
                request.EnableJoinNumber,
                kind: kind);

            if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
            {
                throw new KeyNotFoundException("中控不存在，可能已被删除。");
            }
            if (await ControllerEndpointSupport.FindJoinConflictAsync(
                    db, controllerId, null, trimmedName, request.SendJoinNumber, cancellationToken, kind) is { } conflict)
            {
                return conflict;
            }

            var mapping = new JoinMapping
            {
                ControllerId = controllerId,
                Kind = kind,
                // 新控制点排在当前列表末尾。
                SortOrder = (await db.JoinMappings
                    .Where(item => item.ControllerId == controllerId)
                    .MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1
            };
            ControllerEndpointSupport.ApplyJoinDefinition(mapping, trimmedName, request);
            db.JoinMappings.Add(mapping);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/joins/{mapping.Id}", new
            {
                mapping.Id,
                mapping.ControllerId,
                mapping.Name,
                mapping.Kind,
                mapping.SendJoinNumber,
                mapping.StateJoinNumber,
                mapping.EnableJoinNumber,
                mapping.ShowConfirmationPopup,
                mapping.Version
            });
        }).RequireAuthorization("AdminOnly");

        // PUT /api/joins/{mappingId}：乐观版本校验后更新控制点；已被任务引用的控制点禁止修改信号类型。
        api.MapPut("/joins/{mappingId:guid}", async (
            Guid mappingId,
            JoinMappingDefinitionRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var mapping = await db.JoinMappings.SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            var kind = request.Kind ?? mapping.Kind;
            var trimmedName = DefinitionValidation.ValidateJoin(
                request.Name,
                request.SendJoinNumber,
                request.StateJoinNumber,
                request.EnableJoinNumber,
                kind: kind);

            if (kind != mapping.Kind &&
                (await db.Schedules.AnyAsync(item => item.JoinMappingId == mappingId, cancellationToken) ||
                 await db.ManualTaskTargets.AnyAsync(item => item.JoinMappingId == mappingId, cancellationToken)))
            {
                throw new ConflictException("控制点已被定时或手动任务引用，不能修改信号类型。");
            }
            EndpointValidation.EnsureVersion(mapping.Version, request.Version);

            if (await ControllerEndpointSupport.FindJoinConflictAsync(
                    db,
                    mapping.ControllerId,
                    mappingId,
                    trimmedName,
                    request.SendJoinNumber,
                    cancellationToken,
                    kind) is { } conflict)
            {
                return conflict;
            }

            ControllerEndpointSupport.ApplyJoinDefinition(mapping, trimmedName, request);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // GET /api/joins/{mappingId}/state：读取单个控制点状态 Join 的最新快照，任意已登录用户可访问。
        api.MapGet("/joins/{mappingId:guid}/state", async (
            Guid mappingId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var mapping = await db.JoinMappings.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            var snapshot = await db.JoinSnapshots.AsNoTracking()
                .SingleOrDefaultAsync(item =>
                    item.ControllerId == mapping.ControllerId &&
                    item.Kind == mapping.Kind &&
                    item.JoinNumber == mapping.StateJoinNumber,
                    cancellationToken);
            object? value = mapping.Kind switch
            {
                JoinKind.Digital => snapshot?.DigitalValue ?? false,
                JoinKind.Analog => snapshot?.AnalogValue,
                JoinKind.Serial => snapshot?.SerialValue,
                _ => throw new InvalidDataException($"Unsupported Join kind {mapping.Kind}.")
            };
            return Results.Ok(new
            {
                mapping.Id,
                mapping.ControllerId,
                mapping.Kind,
                mapping.StateJoinNumber,
                Value = value,
                LastReportedAtUtc = snapshot?.LastReportedAtUtc
            });
        }).RequireAuthorization();

        // POST /api/joins/{mappingId}/copy：把单个控制点复制到目标中控；目标上同名或同发送 Join 的旧控制点（及其关联任务）会被覆盖。
        api.MapPost("/joins/{mappingId:guid}/copy", async (
            Guid mappingId,
            CopyJoinMappingsRequest request,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            CancellationToken cancellationToken) =>
        {
            var source = await db.JoinMappings
                .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            var targets = await ControllerEndpointSupport.LoadCopyTargetControllersAsync(
                db, request.ControllerIds, source.ControllerId, cancellationToken);

            foreach (var target in targets)
            {
                var conflicts = await db.JoinMappings
                    .Where(item =>
                        item.ControllerId == target.Id &&
                        (item.Name == source.Name ||
                         (item.Kind == source.Kind && item.SendJoinNumber == source.SendJoinNumber)))
                    .ToListAsync(cancellationToken);
                await ControllerEndpointSupport.RemoveJoinMappingsAsync(db, scheduleService, manualTaskService, conflicts, cancellationToken);

                var sortOrder = (await db.JoinMappings
                    .Where(item => item.ControllerId == target.Id)
                    .MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1;
                db.JoinMappings.Add(ControllerEndpointSupport.CloneMapping(source, target.Id, sortOrder));
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.Ok(new { copiedCount = targets.Count });
        }).RequireAuthorization("AdminOnly");

        // POST /api/controllers/{controllerId}/joins/copy-all：把源中控的全部控制点整体覆盖复制到目标中控。
        api.MapPost("/controllers/{controllerId:guid}/joins/copy-all", async (
            Guid controllerId,
            CopyJoinMappingsRequest request,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            CancellationToken cancellationToken) =>
        {
            // 中控不存在与「存在但没有控制点」是两种不同结果，分别返回 404 与 409。
            if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
            {
                throw new KeyNotFoundException("中控不存在，可能已被删除。");
            }

            var sourceMappings = await db.JoinMappings
                .Where(item => item.ControllerId == controllerId)
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Name)
                .ToListAsync(cancellationToken);
            if (sourceMappings.Count == 0)
            {
                throw new ConflictException("当前教室没有可复制的控制点。");
            }

            var targets = await ControllerEndpointSupport.LoadCopyTargetControllersAsync(
                db, request.ControllerIds, controllerId, cancellationToken);

            foreach (var target in targets)
            {
                var existingMappings = await db.JoinMappings
                    .Where(item => item.ControllerId == target.Id)
                    .ToListAsync(cancellationToken);
                await ControllerEndpointSupport.RemoveJoinMappingsAsync(db, scheduleService, manualTaskService, existingMappings, cancellationToken);

                // 按源中控的顺序重新编号，确保目标排序与源一致。
                for (var index = 0; index < sourceMappings.Count; index++)
                {
                    db.JoinMappings.Add(ControllerEndpointSupport.CloneMapping(sourceMappings[index], target.Id, index));
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.Ok(new { copiedCount = targets.Count, controlPointCount = sourceMappings.Count });
        }).RequireAuthorization("AdminOnly");

        // 配置页拖拽排序后提交完整顺序，控制台按钮按此顺序渲染。
        api.MapPut("/controllers/{controllerId:guid}/joins/order", async (
            Guid controllerId,
            ReorderJoinMappingsRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
            {
                throw new KeyNotFoundException("中控不存在，可能已被删除。");
            }

            var mappings = await db.JoinMappings
                .Where(join => join.ControllerId == controllerId && join.Kind == JoinKind.Digital)
                .ToListAsync(cancellationToken);
            if (mappings.Count == 0)
            {
                throw new KeyNotFoundException("中控还没有控制点。");
            }

            // 排序请求必须恰好包含该中控的全部数字控制点，防止遗漏或重复导致 SortOrder 冲突。
            var requestedIds = request.MappingIds ?? [];
            if (requestedIds.Count != mappings.Count ||
                requestedIds.Distinct().Count() != mappings.Count ||
                requestedIds.Any(id => mappings.All(mapping => mapping.Id != id)))
            {
                throw new ArgumentException("排序必须包含全部控制点且不能重复。");
            }

            var byId = mappings.ToDictionary(mapping => mapping.Id);
            for (var index = 0; index < requestedIds.Count; index++)
            {
                byId[requestedIds[index]].SortOrder = index;
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // DELETE /api/joins/{mappingId}?version=...：乐观版本校验后删除控制点，并级联删除引用它的定时与手动任务。
        api.MapDelete("/joins/{mappingId:guid}", async (
            Guid mappingId,
            int? version,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            CancellationToken cancellationToken) =>
        {
            var mapping = await db.JoinMappings.SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            EndpointValidation.EnsureVersion(mapping.Version, version);

            await scheduleService.DeleteForJoinMappingAsync(mappingId, cancellationToken);
            await manualTaskService.DeleteForJoinMappingAsync(mappingId, cancellationToken);
            db.JoinMappings.Remove(mapping);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // POST /api/joins/{mappingId}/pulse：发送数字按钮脉冲；若配置了使能 Join 则先检查其状态，禁用时拒绝发送。
        api.MapPost("/joins/{mappingId:guid}/pulse", async (
            Guid mappingId,
            ControllerConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            await connectionService.SendDigitalPulseAsync(mappingId, enforceEnableJoin: true, cancellationToken);
            return Results.Accepted();
        }).RequireAuthorization("OperatorOrAdmin");

        // POST /api/joins/{mappingId}/analog：向模拟量控制点发送 0–65535 数值。
        api.MapPost("/joins/{mappingId:guid}/analog", async (
            Guid mappingId,
            SetAnalogJoinRequest request,
            ControllerConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            await connectionService.SendAnalogAsync(mappingId, request.Value, cancellationToken);
            return Results.Accepted();
        }).RequireAuthorization("OperatorOrAdmin");

        // POST /api/joins/{mappingId}/serial：向串口控制点发送字符串。
        api.MapPost("/joins/{mappingId:guid}/serial", async (
            Guid mappingId,
            SetSerialJoinRequest request,
            ControllerConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            await connectionService.SendSerialAsync(mappingId, request.Value, cancellationToken);
            return Results.Accepted();
        }).RequireAuthorization("OperatorOrAdmin");

        return api;
    }
}
