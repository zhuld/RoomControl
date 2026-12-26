using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Controller Endpoints相关的 HTTP API。</summary>
internal static class ControllerEndpoints
{
    /// <summary>注册Controller Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapControllerEndpoints(this IEndpointRouteBuilder api)
    {
        // 中控类型清单供配置页与教室接入表单使用。
        api.MapGet("/controller-types", () => Results.Ok(ControllerAdapterTypes.All));

        api.MapPost("/rooms/{roomId:guid}/controller", async (
            Guid roomId,
            CreateControllerRequest request,
            ControlDbContext db,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            // adapterType：保存adapter Type值。
            var adapterType = DefinitionValidation.ValidateController(
                request.AdapterType, request.Host, request.Port, request.Ipid);
            // room：异步操作返回的 当前关联的教室。
            var room = await db.Rooms.Include(item => item.Controller)
                .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
                ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
            if (room.Controller is not null)
            {
                throw new ConflictException("该教室已接入中控，请先移除原有中控。");
            }

            // controller：新创建的 当前控制器对象。
            var controller = new Controller { RoomId = roomId, Framing = CipFraming.Raw };
            EndpointHelpers.ApplyControllerDefinition(controller, adapterType, request.Host, request.Port, request.Ipid);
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

        api.MapPut("/controllers/{controllerId:guid}", async (
            Guid controllerId,
            UpdateControllerRequest request,
            ControlDbContext db,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            // adapterType：保存adapter Type值。
            var adapterType = DefinitionValidation.ValidateController(
                request.AdapterType, request.Host, request.Port, request.Ipid);

            // controller：异步操作返回的 当前控制器对象。
            var controller = await db.Controllers.SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken)
                ?? throw new KeyNotFoundException("中控不存在，可能已被删除。");
            EndpointHelpers.ApplyControllerDefinition(controller, adapterType, request.Host, request.Port, request.Ipid);
            controller.Enabled = request.Enabled;
            await db.SaveChangesAsync(cancellationToken);
            configNotifier.Notify();
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/controllers/{controllerId:guid}", async (
            Guid controllerId,
            ControlDbContext db,
            ControllerTrafficMonitor trafficMonitor,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            ControllerConfigNotifier configNotifier,
            CancellationToken cancellationToken) =>
        {
            // controller：异步操作返回的 当前控制器对象。
            var controller = await db.Controllers.SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken)
                ?? throw new KeyNotFoundException("中控不存在，可能已被删除。");

            await EndpointHelpers.DeleteControllerDependentsAsync(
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

        api.MapGet("/controllers/{controllerId:guid}/joins", async (
            Guid controllerId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
            {
                throw new KeyNotFoundException("中控不存在，可能已被删除。");
            }

            // mappings：保存mappings值。
            var mappings = await db.JoinMappings.AsNoTracking()
                .Where(item => item.ControllerId == controllerId)
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Name)
                .ToListAsync(cancellationToken);
            // snapshots：保存snapshots值。
            var snapshots = await db.JoinSnapshots.AsNoTracking()
                .Where(item => item.ControllerId == controllerId)
                .ToDictionaryAsync(item => (item.Kind, item.JoinNumber), cancellationToken);

            return Results.Ok(mappings.Select(mapping =>
            {
                snapshots.TryGetValue((mapping.Kind, mapping.StateJoinNumber), out var stateSnapshot);
                // stateValue：保存state Value值。
                object? stateValue = mapping.Kind switch
                {
                    JoinKind.Digital => stateSnapshot?.DigitalValue ?? false,
                    JoinKind.Analog => stateSnapshot?.AnalogValue,
                    JoinKind.Serial => stateSnapshot?.SerialValue,
                    _ => throw new InvalidDataException($"Unsupported Join kind {mapping.Kind}.")
                };
                // enableValue：保存enable Value值。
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

        // Join 映射支持脉冲发送与状态/使能反馈；定时任务复用同一发送服务。
        api.MapPost("/controllers/{controllerId:guid}/joins", async (
            Guid controllerId,
            JoinMappingDefinitionRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // kind：保存kind值。
            var kind = request.Kind ?? JoinKind.Digital;
            // trimmedName：保存名称。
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
            if (await EndpointHelpers.FindJoinConflictAsync(
                    db, controllerId, null, trimmedName, request.SendJoinNumber, cancellationToken, kind) is { } conflict)
            {
                // conflict：保存conflict值。
                return conflict;
            }

            // mapping：保存mapping值。
            var mapping = new JoinMapping
            {
                ControllerId = controllerId,
                Kind = kind,
                // 新控制点排在当前列表末尾。
                SortOrder = (await db.JoinMappings
                    .Where(item => item.ControllerId == controllerId)
                    .MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1
            };
            EndpointHelpers.ApplyJoinDefinition(mapping, trimmedName, request);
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

        api.MapPut("/joins/{mappingId:guid}", async (
            Guid mappingId,
            JoinMappingDefinitionRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // mapping：保存mapping值。
            var mapping = await db.JoinMappings.SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            // kind：保存kind值。
            var kind = request.Kind ?? mapping.Kind;
            // trimmedName：保存名称。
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
            EndpointHelpers.EnsureVersion(mapping.Version, request.Version);

            if (await EndpointHelpers.FindJoinConflictAsync(
                    db,
                    mapping.ControllerId,
                    mappingId,
                    trimmedName,
                    request.SendJoinNumber,
                    cancellationToken,
                    kind) is { } conflict)
            {
                // conflict：保存conflict值。
                return conflict;
            }

            EndpointHelpers.ApplyJoinDefinition(mapping, trimmedName, request);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapGet("/joins/{mappingId:guid}/state", async (
            Guid mappingId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // mapping：保存mapping值。
            var mapping = await db.JoinMappings.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            // snapshot：保存snapshot值。
            var snapshot = await db.JoinSnapshots.AsNoTracking()
                .SingleOrDefaultAsync(item =>
                    item.ControllerId == mapping.ControllerId &&
                    item.Kind == mapping.Kind &&
                    item.JoinNumber == mapping.StateJoinNumber,
                    cancellationToken);
            // value：经判断或转换后的单个值。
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

        api.MapPost("/joins/{mappingId:guid}/copy", async (
            Guid mappingId,
            CopyJoinMappingsRequest request,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            CancellationToken cancellationToken) =>
        {
            // source：保存source值。
            var source = await db.JoinMappings
                .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            // targets：保存targets值。
            var targets = await EndpointHelpers.LoadCopyTargetControllersAsync(
                db, request.ControllerIds, source.ControllerId, cancellationToken);

            // target：当前循环迭代出的元素。
            foreach (var target in targets)
            {
                // conflicts：保存conflicts值。
                var conflicts = await db.JoinMappings
                    .Where(item =>
                        item.ControllerId == target.Id &&
                        (item.Name == source.Name ||
                         (item.Kind == source.Kind && item.SendJoinNumber == source.SendJoinNumber)))
                    .ToListAsync(cancellationToken);
                await EndpointHelpers.RemoveJoinMappingsAsync(db, scheduleService, manualTaskService, conflicts, cancellationToken);

                // sortOrder：保存sort Order值。
                var sortOrder = (await db.JoinMappings
                    .Where(item => item.ControllerId == target.Id)
                    .MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1;
                db.JoinMappings.Add(EndpointHelpers.CloneMapping(source, target.Id, sortOrder));
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.Ok(new { copiedCount = targets.Count });
        }).RequireAuthorization("AdminOnly");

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

            // sourceMappings：保存source Mappings值。
            var sourceMappings = await db.JoinMappings
                .Where(item => item.ControllerId == controllerId)
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Name)
                .ToListAsync(cancellationToken);
            if (sourceMappings.Count == 0)
            {
                throw new ConflictException("当前教室没有可复制的控制点。");
            }

            // targets：保存targets值。
            var targets = await EndpointHelpers.LoadCopyTargetControllersAsync(
                db, request.ControllerIds, controllerId, cancellationToken);

            // target：当前循环迭代出的元素。
            foreach (var target in targets)
            {
                // existingMappings：保存existing Mappings值。
                var existingMappings = await db.JoinMappings
                    .Where(item => item.ControllerId == target.Id)
                    .ToListAsync(cancellationToken);
                await EndpointHelpers.RemoveJoinMappingsAsync(db, scheduleService, manualTaskService, existingMappings, cancellationToken);

                // index：循环使用的局部状态或迭代变量。
                for (var index = 0; index < sourceMappings.Count; index++)
                {
                    db.JoinMappings.Add(EndpointHelpers.CloneMapping(sourceMappings[index], target.Id, index));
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

            // mappings：保存mappings值。
            var mappings = await db.JoinMappings
                .Where(join => join.ControllerId == controllerId && join.Kind == JoinKind.Digital)
                .ToListAsync(cancellationToken);
            if (mappings.Count == 0)
            {
                throw new KeyNotFoundException("中控还没有控制点。");
            }

            // requestedIds：保存requested Ids值。
            var requestedIds = request.MappingIds ?? [];
            if (requestedIds.Count != mappings.Count ||
                requestedIds.Distinct().Count() != mappings.Count ||
                requestedIds.Any(id => mappings.All(mapping => mapping.Id != id)))
            {
                throw new ArgumentException("排序必须包含全部控制点且不能重复。");
            }

            // byId：by Id唯一标识。
            var byId = mappings.ToDictionary(mapping => mapping.Id);
            // index：循环使用的局部状态或迭代变量。
            for (var index = 0; index < requestedIds.Count; index++)
            {
                byId[requestedIds[index]].SortOrder = index;
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/joins/{mappingId:guid}", async (
            Guid mappingId,
            int? version,
            ControlDbContext db,
            ScheduleService scheduleService,
            ManualTaskService manualTaskService,
            CancellationToken cancellationToken) =>
        {
            // mapping：保存mapping值。
            var mapping = await db.JoinMappings.SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
                ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
            EndpointHelpers.EnsureVersion(mapping.Version, version);

            await scheduleService.DeleteForJoinMappingAsync(mappingId, cancellationToken);
            await manualTaskService.DeleteForJoinMappingAsync(mappingId, cancellationToken);
            db.JoinMappings.Remove(mapping);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapPost("/joins/{mappingId:guid}/pulse", async (
            Guid mappingId,
            ControllerConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            await connectionService.SendDigitalPulseAsync(mappingId, enforceEnableJoin: true, cancellationToken);
            return Results.Accepted();
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/joins/{mappingId:guid}/analog", async (
            Guid mappingId,
            SetAnalogJoinRequest request,
            ControllerConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            await connectionService.SendAnalogAsync(mappingId, request.Value, cancellationToken);
            return Results.Accepted();
        }).RequireAuthorization("OperatorOrAdmin");

        api.MapPost("/joins/{mappingId:guid}/serial", async (
            Guid mappingId,
            SetSerialJoinRequest request,
            ControllerConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            await connectionService.SendSerialAsync(mappingId, request.Value, cancellationToken);
            return Results.Accepted();
        }).RequireAuthorization("OperatorOrAdmin");

        // api：保存api值。
        return api;
    }
}
