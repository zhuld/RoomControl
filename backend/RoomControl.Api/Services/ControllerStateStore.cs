using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Hubs;
using RoomControl.Api.Models;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>持久化中控连接和 Join 状态，并向对应房间的 SignalR 客户端推送变化。</summary>
public sealed class ControllerStateStore(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>控制器 SignalR Hub 上下文。</summary>
    IHubContext<ControlHub> hubContext,
    /// <summary>运行期计数。</summary>
    RoomControlDiagnostics diagnostics,
    /// <summary>日志记录器。</summary>
    ILogger<ControllerStateStore> logger)
{
    // 进程级 epoch 与房间级版本号共同标识一次状态流；客户端发现 epoch 变化或版本号跳号时补拉快照。
    private readonly ConcurrentDictionary<Guid, long> _roomVersions = new();

    /// <summary>当前进程的状态流标识；进程重启后客户端应丢弃旧版本号并重新校准。</summary>
    public string StateEpoch { get; } = Guid.NewGuid().ToString("N");

    /// <summary>读取房间当前状态版本；没有推送过状态时为 0。</summary>
    public long GetRoomVersion(Guid roomId) =>
        _roomVersions.TryGetValue(roomId, out var version) ? version : 0;

    /// <summary>
    /// 更新中控在线状态与最近错误；重连成功时先重置使能快照，
    /// 再在同一事务中写入连接审计并向该教室推送 <c>controllerStatusChanged</c>。
    /// </summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="isOnline">是否在线。</param>
    /// <param name="error">最近错误信息，可为空。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SetConnectionAsync(Guid controllerId, bool isOnline, string? error, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var controller = await db.Controllers
            .Include(item => item.Room)
            .SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken);
        if (controller is null)
        {
            return;
        }

        var wasOnline = controller.IsOnline;
        if (wasOnline != isOnline)
        {
            diagnostics.RecordConnectionChange();
        }

        controller.IsOnline = isOnline;
        controller.LastError = error;
        controller.UpdatedAtUtc = DateTimeOffset.UtcNow;
        // 只有在线状态发生翻转时才写连接审计，避免重复上报产生冗余日志。
        if (isOnline)
        {
            // 重连后使能状态必须重新由设备上报，不能沿用断线前的缓存值；重置与连接状态在同一事务提交。
            await ResetEnableSnapshotsAsync(db, controllerId, cancellationToken);
            if (!wasOnline)
            {
                AddConnectionAuditLog(db, controller, isOnline: true);
            }
        }
        else if (wasOnline)
        {
            AddConnectionAuditLog(db, controller, isOnline: false);
        }

        await db.SaveChangesAsync(cancellationToken);
        await BroadcastAsync(
            controller.RoomId,
            "controllerStatusChanged",
            version => new
            {
                controllerId,
                roomId = controller.RoomId,
                controller.IsOnline,
                controller.LastError,
                controller.UpdatedAtUtc,
                epoch = StateEpoch,
                version
            });
    }

    /// <summary>
    /// 批量保存同一中控的一批 Join 更新，整批只查询和提交一次数据库。
    /// 审计与推送仍按上报顺序逐条产生，保证界面与日志顺序一致。
    /// </summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="updates">按上报顺序排列的 Join 更新。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SaveJoinUpdatesAsync(
        Guid controllerId,
        IReadOnlyList<AdapterJoinUpdate> updates,
        CancellationToken cancellationToken)
    {
        if (updates.Count == 0)
        {
            return;
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var controller = await db.Controllers.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken);
        if (controller is null)
        {
            return;
        }

        // 按本批涉及的 Join 编号与类型一次性预取快照和映射，减少循环内查询。
        var joinNumbers = updates.Select(update => update.JoinNumber).Distinct().ToArray();
        var kinds = updates.Select(update => (JoinKind)update.Kind).Distinct().ToArray();
        // 以控制器、信号类型、Join 编号组成的复合键更新最新快照。
        var snapshots = await db.JoinSnapshots
            .Where(snapshot =>
                snapshot.ControllerId == controllerId &&
                kinds.Contains(snapshot.Kind) &&
                joinNumbers.Contains(snapshot.JoinNumber))
            .ToDictionaryAsync(snapshot => (snapshot.Kind, snapshot.JoinNumber), cancellationToken);

        var mappings = await db.JoinMappings.AsNoTracking()
            .Where(join =>
                join.ControllerId == controllerId &&
                kinds.Contains(join.Kind) &&
                (joinNumbers.Contains(join.StateJoinNumber) || joinNumbers.Contains(join.EnableJoinNumber)))
            .Select(join => new { join.Id, join.Name, join.Kind, join.StateJoinNumber, join.EnableJoinNumber })
            .ToArrayAsync(cancellationToken);

        // 房间信息只在首次需要写状态审计时懒加载；所有更新共用同一上报时间戳。
        Room? room = null;
        var reportedAt = DateTimeOffset.UtcNow;
        foreach (var update in updates)
        {
            var kind = (JoinKind)update.Kind;
            var key = (kind, update.JoinNumber);
            if (!snapshots.TryGetValue(key, out var snapshot))
            {
                snapshot = new JoinSnapshot
                {
                    ControllerId = controllerId,
                    Kind = kind,
                    JoinNumber = update.JoinNumber
                };
                db.JoinSnapshots.Add(snapshot);
                snapshots[key] = snapshot;
            }

            var previousValue = ReadValue(snapshot);
            var currentValue = ReadValue(update);
            // 只有值真正变化才写状态审计；首次创建快照时 previousValue 为 null，与有效值不等。
            if (!Equals(previousValue, currentValue))
            {
                room ??= await db.Rooms.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == controller.RoomId, cancellationToken);
                AddStateAuditLog(
                    db,
                    room,
                    mappings
                        .Where(join => join.Kind == kind &&
                            (join.StateJoinNumber == update.JoinNumber ||
                             (kind == JoinKind.Digital && join.EnableJoinNumber == update.JoinNumber)))
                        .Select(join => join.Name),
                    update.JoinNumber,
                    FormatStateChange(kind, update.JoinNumber, previousValue, currentValue));
            }

            WriteValue(snapshot, update);
            snapshot.LastReportedAtUtc = reportedAt;
        }

        await db.SaveChangesAsync(cancellationToken);
        diagnostics.RecordJoinUpdates(updates.Count);
        // 落库后再按上报顺序逐条推送，保证客户端收到的事件顺序与数据库一致。
        foreach (var update in updates)
        {
            var kind = (JoinKind)update.Kind;
            await BroadcastJoinStateAsync(
                controller.RoomId,
                controllerId,
                mappings
                    .Where(join => join.Kind == kind &&
                        (join.StateJoinNumber == update.JoinNumber ||
                         (kind == JoinKind.Digital && join.EnableJoinNumber == update.JoinNumber)))
                    .Select(join => join.Id)
                    .ToArray(),
                kind,
                update.JoinNumber,
                ReadValue(update),
                snapshots[(kind, update.JoinNumber)].LastReportedAtUtc);
        }
    }

    /// <summary>
    /// 一次状态回放结束时调用：中控只在回放中上报高电平的 Join，
    /// 未出现在本次回放里的状态 Join 视为低电平，避免界面停留在过期的高电平。
    /// </summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="reportedJoinNumbers">本次回放上报的 Join 号集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ReconcileStateSnapshotsAsync(
        Guid controllerId,
        IReadOnlyCollection<int> reportedJoinNumbers,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var controller = await db.Controllers.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken);
        if (controller is null)
        {
            return;
        }

        var mappings = await db.JoinMappings.AsNoTracking()
            .Where(join => join.ControllerId == controllerId && join.Kind == JoinKind.Digital)
            .Select(join => new { join.Id, join.Name, join.StateJoinNumber, join.EnableJoinNumber })
            .ToArrayAsync(cancellationToken);
        var stateJoinNumbers = mappings
            .Select(join => join.StateJoinNumber)
            .Where(join => join > 0)
            .Distinct()
            .ToArray();
        if (stateJoinNumbers.Length == 0)
        {
            return;
        }

        // 回放刚结束，本次上报的 Join 已按序写入；仍为高电平且本次没有上报的才需要纠正为低电平。
        // 先按状态 Join 编号取回快照，再在内存中比较上报集合，避免把设备上报的全部编号展开成 SQL IN 参数。
        var reportedJoins = reportedJoinNumbers.ToHashSet();
        // 只处理这些状态 Join 中仍为高电平、且本次回放未包含的快照。
        var staleSnapshots = (await db.JoinSnapshots
                .Where(snapshot =>
                    snapshot.ControllerId == controllerId &&
                    snapshot.Kind == JoinKind.Digital &&
                    stateJoinNumbers.Contains(snapshot.JoinNumber) &&
                    snapshot.DigitalValue)
                .ToListAsync(cancellationToken))
            .Where(snapshot => !reportedJoins.Contains(snapshot.JoinNumber))
            .ToList();
        if (staleSnapshots.Count == 0)
        {
            return;
        }

        foreach (var snapshot in staleSnapshots)
        {
            snapshot.DigitalValue = false;
        }

        // 回放结束后的纠偏同样是状态变化，需要留痕。
        var room = await db.Rooms.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == controller.RoomId, cancellationToken);
        // 每个被纠正为低电平的快照写一条状态审计日志。
        foreach (var snapshot in staleSnapshots)
        {
            AddStateAuditLog(
                db,
                room,
                mappings
                    .Where(join => join.StateJoinNumber == snapshot.JoinNumber || join.EnableJoinNumber == snapshot.JoinNumber)
                    .Select(join => join.Name),
                snapshot.JoinNumber,
                $"状态变更 Join {snapshot.JoinNumber}：高电平 → 低电平");
        }

        await db.SaveChangesAsync(cancellationToken);

        foreach (var snapshot in staleSnapshots)
        {
            var mappingIds = mappings
                .Where(join => join.StateJoinNumber == snapshot.JoinNumber || join.EnableJoinNumber == snapshot.JoinNumber)
                .Select(join => join.Id)
                .ToArray();
            await BroadcastJoinStateAsync(
                controller.RoomId,
                controllerId,
                mappingIds,
                JoinKind.Digital,
                snapshot.JoinNumber,
                snapshot.DigitalValue,
                snapshot.LastReportedAtUtc);
        }
    }

    /// <summary>进程启动时清除残留的在线标记，并把所有数字快照重置为低电平。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task MarkAllOfflineAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 上次进程退出时无法可靠写离线状态，启动时将数据库残留的在线标记统一清除。
        var onlineControllers = await db.Controllers
            .Include(item => item.Room)
            .Where(item => item.IsOnline)
            .ToListAsync(cancellationToken);
        foreach (var controller in onlineControllers)
        {
            controller.IsOnline = false;
            controller.LastError = "API 正在启动，等待重新连接。";
            controller.UpdatedAtUtc = DateTimeOffset.UtcNow;
            AddConnectionAuditLog(db, controller, isOnline: false);
        }

        // 启动后尚未收到设备回报，所有状态按低电平处理，避免沿用上次进程留下的高电平。
        var highSnapshots = await db.JoinSnapshots
            .Where(snapshot => snapshot.Kind == JoinKind.Digital && snapshot.DigitalValue)
            .ToListAsync(cancellationToken);
        // 数字量快照统一归零，等待设备重连后重新上报。
        foreach (var snapshot in highSnapshots)
        {
            snapshot.DigitalValue = false;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>在待提交的数据库上下文中追加一条中控上下线审计记录（操作者为「系统」）。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="controller">中控实体（需已加载 Room 导航属性）。</param>
    /// <param name="isOnline">true 表示连接成功，false 表示连接断开。</param>
    private static void AddConnectionAuditLog(ControlDbContext db, Controller controller, bool isOnline) =>
        db.AuditLogs.Add(new AuditLog
        {
            Category = AuditLogCategories.Connection,
            Action = isOnline ? "中控连接成功" : "中控连接断开",
            Target = $"{AuditLogFormatting.FormatRoom(controller.Room)}· 中控「{controller.Name}」",
            Actor = "系统",
        });

    // 设备上报与回放纠偏共用同一套状态日志格式。
    private static void AddStateAuditLog(
        ControlDbContext db,
        Room? room,
        IEnumerable<string> joinNames,
        int joinNumber,
        string action) =>
        db.AuditLogs.Add(new AuditLog
        {
            Category = AuditLogCategories.State,
            Action = action,
            Target = AuditLogFormatting.FormatJoinTarget(
                room,
                joinNames.Distinct().ToArray(),
                joinNumber),
            Actor = "设备",
        });

    /// <summary>推送 Join 状态/数值变化：数字量走 joinStateChanged，模拟与串口走 joinValueChanged。</summary>
    /// <param name="roomId">所属教室主键。</param>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="mappingIds">关联的控制点映射主键集合。</param>
    /// <param name="kind">Join 类型。</param>
    /// <param name="joinNumber">Join 编号。</param>
    /// <param name="value">最新值。</param>
    /// <param name="lastReportedAtUtc">最近上报时间。</param>
    private Task BroadcastJoinStateAsync(
        Guid roomId,
        Guid controllerId,
        Guid[] mappingIds,
        JoinKind kind,
        int joinNumber,
        object? value,
        DateTimeOffset? lastReportedAtUtc) =>
        BroadcastAsync(
            roomId,
            kind == JoinKind.Digital ? "joinStateChanged" : "joinValueChanged",
            version => new
            {
                controllerId,
                roomId,
                mappingIds,
                kind = kind.ToString().ToLowerInvariant(),
                joinNumber,
                value,
                lastReportedAtUtc,
                epoch = StateEpoch,
                version
            });

    /// <summary>按 Join 类型从数据库快照读取当前值。</summary>
    /// <param name="snapshot">Join 快照实体。</param>
    /// <returns>数字量返回 bool，模拟量返回数值，串口返回文本；未知类型抛出异常。</returns>
    private static object? ReadValue(JoinSnapshot snapshot) => snapshot.Kind switch
    {
        JoinKind.Digital => snapshot.DigitalValue,
        JoinKind.Analog => snapshot.AnalogValue,
        JoinKind.Serial => snapshot.SerialValue,
        _ => throw new InvalidDataException($"Unsupported Join kind {snapshot.Kind}.")
    };

    /// <summary>按 Join 类型从设备上报更新读取值；缺少对应值字段时抛出 <see cref="InvalidDataException"/>。</summary>
    /// <param name="update">设备上报的 Join 更新。</param>
    /// <returns>上报值。</returns>
    private static object ReadValue(AdapterJoinUpdate update) => update.Kind switch
    {
        AdapterJoinKind.Digital => update.DigitalValue
            ?? throw new InvalidDataException("A digital Join update has no value."),
        AdapterJoinKind.Analog => update.AnalogValue
            ?? throw new InvalidDataException("An analog Join update has no value."),
        AdapterJoinKind.Serial => update.SerialValue
            ?? throw new InvalidDataException("A serial Join update has no value."),
        _ => throw new InvalidDataException($"Unsupported Join kind {update.Kind}.")
    };

    /// <summary>按 Join 类型把设备上报值写入数据库快照；缺少值字段时抛出 <see cref="InvalidDataException"/>。</summary>
    /// <param name="snapshot">待更新的 Join 快照。</param>
    /// <param name="update">设备上报的 Join 更新。</param>
    private static void WriteValue(JoinSnapshot snapshot, AdapterJoinUpdate update)
    {
        switch (update.Kind)
        {
            case AdapterJoinKind.Digital:
                snapshot.DigitalValue = update.DigitalValue
                    ?? throw new InvalidDataException("A digital Join update has no value.");
                break;
            case AdapterJoinKind.Analog:
                snapshot.AnalogValue = update.AnalogValue
                    ?? throw new InvalidDataException("An analog Join update has no value.");
                break;
            case AdapterJoinKind.Serial:
                snapshot.SerialValue = update.SerialValue
                    ?? throw new InvalidDataException("A serial Join update has no value.");
                break;
            default:
                throw new InvalidDataException($"Unsupported Join kind {update.Kind}.");
        }
    }

    /// <summary>生成状态变更审计描述：数字量显示高/低电平，模拟量显示前后值，串口只记录已更新。</summary>
    /// <param name="kind">Join 类型。</param>
    /// <param name="joinNumber">Join 编号。</param>
    /// <param name="previous">变化前的值。</param>
    /// <param name="current">变化后的值。</param>
    /// <returns>可读中文状态变更文本。</returns>
    private static string FormatStateChange(JoinKind kind, int joinNumber, object? previous, object current) =>
        kind switch
        {
            JoinKind.Digital =>
                $"状态变更 Join {joinNumber}：{AuditLogFormatting.FormatLevel((bool)previous!)} → {AuditLogFormatting.FormatLevel((bool)current)}",
            JoinKind.Analog => $"模拟 Join {joinNumber} 状态已更新：{previous ?? "未上报"} → {current}",
            JoinKind.Serial => $"串口 Join {joinNumber} 状态已更新",
            _ => throw new InvalidDataException($"Unsupported Join kind {kind}.")
        };

    /// <summary>记录状态写入失败日志（供网关事件回调兜底使用）。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="exception">写入或推送过程中捕获的异常。</param>
    public void LogUpdateFailure(Guid controllerId, Exception exception) =>
        logger.LogError(exception, "Failed to persist CIP state update for controller {ControllerId}", controllerId);

    /// <summary>
    /// 状态已落库后再推送；推送使用独立令牌，避免设备读取循环停止时取消提醒，
    /// 推送失败也只记录日志，不影响已经保存的状态。
    /// </summary>
    /// <param name="roomId">目标教室主键，对应 SignalR 分组 <c>room:{roomId}</c>。</param>
    /// <param name="method">推送的 SignalR 方法名。</param>
    /// <param name="payloadFactory">以当前房间版本号构造推送载荷。</param>
    private async Task BroadcastAsync(Guid roomId, string method, Func<long, object> payloadFactory)
    {
        // 先递增版本再推送：即使推送失败，客户端也会因跳号而补拉快照。
        var version = _roomVersions.AddOrUpdate(roomId, 1, (_, current) => current + 1);
        try
        {
            await hubContext.Clients.Group($"room:{roomId}")
                .SendAsync(method, payloadFactory(version), CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to broadcast {Method} for room {RoomId}.", method, roomId);
        }
    }

    /// <summary>重连时把该中控所有使能 Join 的数字快照重置为低电平，强制等待设备重新上报。</summary>
    /// <param name="db">当前数据库上下文（不在此方法内提交）。</param>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task ResetEnableSnapshotsAsync(
        ControlDbContext db,
        Guid controllerId,
        CancellationToken cancellationToken)
    {
        // 仅重置使能 Join；普通状态 Join 保留最后状态，等待状态回放刷新。
        var enableJoinNumbers = await db.JoinMappings.AsNoTracking()
            .Where(join =>
                join.ControllerId == controllerId &&
                join.Kind == JoinKind.Digital &&
                join.EnableJoinNumber > 0)
            .Select(join => join.EnableJoinNumber)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        if (enableJoinNumbers.Length == 0)
        {
            return;
        }

        var snapshots = await db.JoinSnapshots
            .Where(snapshot =>
                snapshot.ControllerId == controllerId &&
                snapshot.Kind == JoinKind.Digital &&
                enableJoinNumbers.Contains(snapshot.JoinNumber))
            .ToListAsync(cancellationToken);
        foreach (var snapshot in snapshots)
        {
            snapshot.DigitalValue = false;
        }
    }
}
