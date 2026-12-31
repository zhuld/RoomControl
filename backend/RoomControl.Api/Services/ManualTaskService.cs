using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>维护手动任务定义，并在总览按钮触发时批量下发控制脉冲、保存执行摘要。</summary>
public sealed class ManualTaskService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>控制命令发送器。</summary>
    IControlCommandSender connectionService,
    /// <summary>审计日志写入器。</summary>
    AuditLogWriter auditLogWriter,
    /// <summary>日志记录器。</summary>
    ILogger<ManualTaskService> logger)
{
    /// <summary>读取全部手动任务及其目标，供设置页与总览按钮渲染。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>手动任务列表。</returns>
    public async Task<IReadOnlyList<ManualTask>> GetAllAsync(CancellationToken cancellationToken)
    {
        // 只读加载任务、目标、控制点与中控教室关联，按排序值和管理名称稳定展示。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.ManualTasks.AsNoTracking()
            .Include(task => task.Targets)
            .ThenInclude(target => target.JoinMapping)
            .ThenInclude(mapping => mapping!.Controller)
            .OrderBy(task => task.SortOrder)
            .ThenBy(task => task.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>创建手动任务；目标必须来自同一控制点名称，每个控制点保留教室名称快照。</summary>
    /// <param name="mappingIds">控制点映射 ID 列表。</param>
    /// <param name="name">任务名称。</param>
    /// <param name="confirmBeforeRun">执行前是否要求二次确认。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>创建后的手动任务，包含目标与控制点关联。</returns>
    /// <remarks>名称去空白后不可重复；目标控制点必须全部存在、为数字类型且同名；SortOrder 追加到现有末尾。</remarks>
    public async Task<ManualTask> CreateAsync(
        IReadOnlyList<Guid>? mappingIds,
        string name,
        bool confirmBeforeRun,
        CancellationToken cancellationToken)
    {
        // 加载映射并校验同属数字控制点、名称一致，同时每个目标保存教室名称快照。
        var mappings = await LoadMappingsAsync(mappingIds, cancellationToken);
        // 去除首尾空白并校验名称非空且不超过 120 字符。
        var normalizedName = NormalizeName(name);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 手动任务显示为总览按钮，重名会让按钮无法区分。
        if (await db.ManualTasks.AnyAsync(item => item.Name == normalizedName, cancellationToken))
        {
            throw new ConflictException($"手动任务「{normalizedName}」已存在，请使用其他名称。");
        }

        // 新任务排在末尾；JoinName 取首个控制点名称作为按钮标识。
        var task = new ManualTask
        {
            Name = normalizedName,
            JoinName = mappings[0].Name,
            ConfirmBeforeRun = confirmBeforeRun,
            SortOrder = (await db.ManualTasks.MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1
        };
        foreach (var mapping in mappings)
        {
            task.Targets.Add(NewTarget(task.Id, mapping));
        }
        db.ManualTasks.Add(task);
        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(db, task.Id, cancellationToken);
    }

    /// <summary>更新任务定义与目标集合，不校验客户端版本。</summary>
    /// <param name="taskId">任务主键。</param>
    /// <param name="mappingIds">控制点映射 ID 列表。</param>
    /// <param name="name">任务名称。</param>
    /// <param name="confirmBeforeRun">执行前是否要求二次确认。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>更新后的手动任务。</returns>
    public Task<ManualTask> UpdateAsync(
        Guid taskId,
        IReadOnlyList<Guid>? mappingIds,
        string name,
        bool confirmBeforeRun,
        CancellationToken cancellationToken) =>
        UpdateAsync(taskId, mappingIds, name, confirmBeforeRun, null, cancellationToken);

    /// <summary>覆盖任务定义与目标集合；执行记录保留。</summary>
    /// <param name="taskId">任务主键。</param>
    /// <param name="mappingIds">控制点映射 ID 列表。</param>
    /// <param name="name">任务名称。</param>
    /// <param name="confirmBeforeRun">执行前是否要求二次确认。</param>
    /// <param name="expectedVersion">客户端读取到的版本；为空表示不校验。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>更新后的手动任务。</returns>
    /// <remarks>版本不匹配或名称重复抛出 <see cref="ConflictException"/>；目标重建与任务更新在同一事务中提交。</remarks>
    public async Task<ManualTask> UpdateAsync(
        Guid taskId,
        IReadOnlyList<Guid>? mappingIds,
        string name,
        bool confirmBeforeRun,
        int? expectedVersion,
        CancellationToken cancellationToken)
    {
        // 重新校验映射存在、同属数字类型且名称一致。
        var mappings = await LoadMappingsAsync(mappingIds, cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var task = await db.ManualTasks
            .SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken)
            ?? throw new KeyNotFoundException("手动任务不存在，可能已被删除。");
        // 乐观并发校验：客户端读取后若任务已被其他用户修改则要求刷新。
        if (expectedVersion is { } version && version != task.Version)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }

        var normalizedName = NormalizeName(name);
        if (await db.ManualTasks.AnyAsync(
                item => item.Id != taskId && item.Name == normalizedName,
                cancellationToken))
        {
            throw new ConflictException($"手动任务「{normalizedName}」已存在，请使用其他名称。");
        }

        task.Name = normalizedName;
        task.JoinName = mappings[0].Name;
        task.ConfirmBeforeRun = confirmBeforeRun;
        task.Version++;

        // 目标重建是“先删后插”的多条语句，必须与任务本身一起提交；
        // 否则插入失败会让任务丢失全部目标。
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.ManualTaskTargets
            .Where(item => item.ManualTaskId == taskId)
            .ExecuteDeleteAsync(cancellationToken);
        foreach (var mapping in mappings)
        {
            db.ManualTaskTargets.Add(NewTarget(task.Id, mapping));
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetAsync(db, task.Id, cancellationToken);
    }

    /// <summary>删除任务及其全部目标与执行记录。</summary>
    /// <param name="taskId">任务主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteAsync(Guid taskId, CancellationToken cancellationToken) =>
        await DeleteAsync(taskId, null, cancellationToken);

    /// <summary>删除任务及其全部目标与执行记录；expectedVersion 非空时校验乐观并发版本。</summary>
    /// <param name="taskId">任务主键。</param>
    /// <param name="expectedVersion">客户端读取到的版本；为空表示不校验。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteAsync(Guid taskId, int? expectedVersion, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var task = await db.ManualTasks.SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken)
            ?? throw new KeyNotFoundException("手动任务不存在，可能已被删除。");
        // expectedVersion 为空时跳过乐观并发校验。
        if (expectedVersion is { } version && version != task.Version)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }
        await DeleteTasksAsync(db, [task], cancellationToken);
    }

    /// <summary>按提交的完整顺序重排全部任务，让总览按钮与设置页列表保持一致。</summary>
    /// <param name="taskIds">按期望顺序排列的任务 ID 列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>没有任务时抛出 <see cref="KeyNotFoundException"/>；列表未覆盖全部任务、含重复或未知 ID 时抛出 <see cref="ArgumentException"/>。</remarks>
    public async Task ReorderAsync(IReadOnlyList<Guid>? taskIds, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var tasks = await db.ManualTasks.ToListAsync(cancellationToken);
        if (tasks.Count == 0)
        {
            throw new KeyNotFoundException("还没有手动任务。");
        }

        // 提交列表必须与现有任务集合完全一致：无缺失、无重复、无未知 ID。
        var requestedIds = taskIds ?? [];
        if (requestedIds.Count != tasks.Count ||
            requestedIds.Distinct().Count() != tasks.Count ||
            requestedIds.Any(id => tasks.All(task => task.Id != id)))
        {
            throw new ArgumentException("排序必须包含全部手动任务且不能重复。");
        }

        // 用提交顺序重写 SortOrder，使排序值与列表位置一一对应。
        var byId = tasks.ToDictionary(task => task.Id);
        for (var index = 0; index < requestedIds.Count; index++)
        {
            byId[requestedIds[index]].SortOrder = index;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>读取某任务最近的执行摘要，按开始时间倒序。</summary>
    /// <param name="taskId">任务主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>执行摘要列表。</returns>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>最近若干条执行摘要，按开始时间倒序。</returns>
    public async Task<IReadOnlyList<ManualTaskExecution>> GetExecutionsAsync(
        Guid taskId,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.ManualTaskExecutions.AsNoTracking()
            .Where(item => item.ManualTaskId == taskId)
            .OrderByDescending(item => item.StartedAtUtc)
            .Take(Limits.RecentExecutionLimit)
            .ToListAsync(cancellationToken);
    }

    /// <summary>逐个教室下发脉冲并记录汇总；单间失败不影响其余教室，每条指令单独写入操作记录。</summary>
    /// <param name="taskId">任务主键。</param>
    /// <param name="actor">执行者用户名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>手动任务执行结果与逐教室明细。</returns>
    /// <remarks>
    /// 任务不存在抛出 <see cref="KeyNotFoundException"/>，任务没有目标抛出 <see cref="ConflictException"/>。
    /// 目标按教室名称稳定排序依次发送；单个目标发送异常按失败记录并继续其余目标，取消令牌触发时取消继续下发。
    /// 每次执行都会保存一条汇总记录，并尝试为每个目标写入旁路操作审计。
    /// </remarks>
    public async Task<ManualTaskRunResult> RunAsync(
        Guid taskId,
        string actor,
        CancellationToken cancellationToken)
    {
        // 只读加载任务与目标映射，执行期间不修改任务定义。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var task = await db.ManualTasks.AsNoTracking()
            .Include(item => item.Targets)
            .ThenInclude(target => target.JoinMapping)
            .SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken)
            ?? throw new KeyNotFoundException("手动任务不存在，可能已被删除。");
        if (task.Targets.Count == 0)
        {
            throw new ConflictException("手动任务没有可执行的控制点，请先编辑任务。");
        }

        // 先记录操作实际开始时间，执行结束后与耗时一起写入摘要。
        var startedAt = DateTimeOffset.UtcNow;
        var results = new List<ManualTaskRunTargetResult>(task.Targets.Count);
        // 按教室名称排序逐个下发，保证结果明细顺序稳定可复现。
        foreach (var target in task.Targets.OrderBy(item => item.RoomName, StringComparer.Ordinal))
        {
            if (target.JoinMappingId is not { } mappingId)
            {
                // 控制点已被删除时记录失败并留痕，不中断其余教室。
                results.Add(RunTargetResult(target, "Failed", "控制点已删除。"));
                await TryWriteCommandAuditAsync(
                    task,
                    target,
                    null,
                    "执行手动任务（控制点已删除）",
                    AuditLogResults.TargetMissing,
                    actor);
                continue;
            }

            // 预先取出 Join 号用于操作记录描述。
            var sendJoinNumber = target.JoinMapping?.SendJoinNumber;
            try
            {
                // 手动任务由总览按钮触发，与定时任务一致，不受使能 Join 限制。
                await connectionService.SendDigitalPulseAsync(mappingId, enforceEnableJoin: false, cancellationToken);
                results.Add(RunTargetResult(target, "Succeeded", null));
                await TryWriteCommandAuditAsync(
                    task,
                    target,
                    sendJoinNumber,
                    "执行手动任务",
                    AuditLogResults.CommandAccepted,
                    actor);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 单个目标失败不影响其余教室；取消异常继续向上传播以响应取消。
                logger.LogWarning(exception, "Manual task {TaskId} failed for target {TargetId}.", task.Id, target.Id);
                results.Add(RunTargetResult(target, "Failed", exception.Message));
                await TryWriteCommandAuditAsync(
                    task,
                    target,
                    sendJoinNumber,
                    "执行手动任务",
                    AuditLogResults.FromException(exception),
                    actor);
            }
        }

        // 汇总成功/失败数量并推导整体状态：全成功 Succeeded、全失败 Failed、其余 Partial。
        var succeededCount = results.Count(item => item.Status == "Succeeded");
        var failedCount = results.Count - succeededCount;
        var completedAt = DateTimeOffset.UtcNow;
        var execution = new ManualTaskExecution
        {
            ManualTaskId = task.Id,
            StartedAtUtc = startedAt,
            CompletedAtUtc = completedAt,
            SucceededCount = succeededCount,
            FailedCount = failedCount,
            Status = failedCount == 0 ? "Succeeded" : succeededCount == 0 ? "Failed" : "Partial",
            Error = FormatErrorSummary(results)
        };
        db.ManualTaskExecutions.Add(execution);
        await db.SaveChangesAsync(cancellationToken);

        return new ManualTaskRunResult(
            execution.Id,
            task.Name,
            startedAt,
            completedAt,
            succeededCount,
            failedCount,
            results);
    }

    /// <summary>控制点被删除时移除对应目标，并清理不再覆盖任何教室的任务。</summary>
    /// <param name="mappingId">控制点映射主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteForJoinMappingAsync(Guid mappingId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 定位引用该控制点的目标，删除后顺带清理不再覆盖任何教室的任务。
        var targets = await db.ManualTaskTargets
            .Where(item => item.JoinMappingId == mappingId)
            .ToListAsync(cancellationToken);
        await RemoveTargetsAsync(db, targets, cancellationToken);
    }

    /// <summary>中控或教室被删除时移除其控制点上的目标，并清理不再覆盖任何教室的任务。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteForControllerAsync(Guid controllerId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 先找出中控下的全部控制点，再删除引用这些控制点的目标。
        var mappingIds = await db.JoinMappings.AsNoTracking()
            .Where(item => item.ControllerId == controllerId)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        if (mappingIds.Count == 0)
        {
            return;
        }

        var targets = await db.ManualTaskTargets
            .Where(item => item.JoinMappingId != null && mappingIds.Contains(item.JoinMappingId.Value))
            .ToListAsync(cancellationToken);
        await RemoveTargetsAsync(db, targets, cancellationToken);
    }

    /// <summary>操作记录是旁路留痕：写入失败只记服务端日志，不影响其余教室继续下发。</summary>
    /// <param name="task">所属手动任务。</param>
    /// <param name="target">本次操作的目标快照。</param>
    /// <param name="sendJoinNumber">控制点发送 Join 号；控制点已删除时为空。</param>
    /// <param name="action">操作描述前缀。</param>
    /// <param name="statusCode">操作结果状态码。</param>
    /// <param name="actor">执行者用户名。</param>
    private async Task TryWriteCommandAuditAsync(
        ManualTask task,
        ManualTaskTarget target,
        int? sendJoinNumber,
        string action,
        int statusCode,
        string actor)
    {
        try
        {
            await auditLogWriter.WriteAsync(
                AuditLogCategories.Control,
                sendJoinNumber is { } number ? $"{action} Join {number}" : action,
                $"教室「{target.RoomName}」· 控制点「{target.JoinName}」· 手动任务「{task.Name}」",
                actor,
                statusCode);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to write command audit log for manual task {TaskId}.",
                task.Id);
        }
    }

    /// <summary>按 ID 重新加载任务及其目标、控制点与教室关联，供写入后返回完整快照。</summary>
    /// <param name="db">当前数据库上下文。</param>
    /// <param name="taskId">任务主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>包含完整关联的任务实体。</returns>
    private static async Task<ManualTask> GetAsync(
        ControlDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        await db.ManualTasks.AsNoTracking()
            .Include(task => task.Targets)
            .ThenInclude(target => target.JoinMapping)
            .ThenInclude(mapping => mapping!.Controller)
            .SingleAsync(task => task.Id == taskId, cancellationToken);

    /// <summary>加载并校验手动任务的控制点映射，要求所有控制点名称一致。</summary>
    /// <param name="mappingIds">控制点映射 ID 列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>通过校验的控制点映射列表。</returns>
    private async Task<List<JoinMapping>> LoadMappingsAsync(
        IReadOnlyList<Guid>? mappingIds,
        CancellationToken cancellationToken)
    {
        // 复用任务控制点加载逻辑：至少一个、全部存在且均为数字控制点。
        var mappings = await JoinMappingLoader.LoadTaskMappingsAsync(
            contextFactory, mappingIds, "手动任务", cancellationToken);

        // 一个按钮只对应一个控制点；多间教室必须使用同名控制点。
        if (mappings.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            throw new ArgumentException("一个手动任务只能对应同名控制点，请调整教室范围。");
        }

        return mappings;
    }

    /// <summary>构造单个教室的下发结果。</summary>
    /// <param name="target">目标快照。</param>
    /// <param name="status">结果状态（Succeeded/Failed）。</param>
    /// <param name="error">失败原因，成功时为 null。</param>
    /// <returns>下发结果记录。</returns>
    private static ManualTaskRunTargetResult RunTargetResult(ManualTaskTarget target, string status, string? error) =>
        new(target.Id, target.RoomName, target.JoinName, status, error);

    /// <summary>创建任务目标实体，并快照教室名称与控制点名称。</summary>
    /// <param name="taskId">所属任务主键。</param>
    /// <param name="mapping">控制点映射。</param>
    /// <returns>新的任务目标实体。</returns>
    private static ManualTaskTarget NewTarget(Guid taskId, JoinMapping mapping) =>
        new()
        {
            ManualTaskId = taskId,
            JoinMappingId = mapping.Id,
            RoomName = mapping.Controller.Room.Name,
            JoinName = mapping.Name
        };

    /// <summary>规范化并校验手动任务名称。</summary>
    /// <param name="name">原始名称。</param>
    /// <returns>去除首尾空白后的名称。</returns>
    /// <remarks>名称为空或超过 120 个字符时抛出 <see cref="ArgumentException"/>。</remarks>
    private static string NormalizeName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > 120)
        {
            throw new ArgumentException("手动任务名称必填且不能超过 120 个字符。");
        }

        return trimmed;
    }

    /// <summary>汇总失败教室的错误信息，以分号连接并截断到 2000 字符以内。</summary>
    /// <param name="results">本次执行的全部目标结果。</param>
    /// <returns>没有失败时为 null；否则返回错误摘要字符串。</returns>
    private static string? FormatErrorSummary(IEnumerable<ManualTaskRunTargetResult> results)
    {
        // 只收集失败目标，错误文本为空时使用默认提示。
        var failures = results
            .Where(item => item.Status == "Failed")
            .Select(item => $"{item.RoomName}：{item.Error ?? "发送失败"}")
            .ToArray();
        if (failures.Length == 0)
        {
            return null;
        }

        // 限制错误摘要长度，避免超出数据库字段上限；超长时尾部用省略号。
        var summary = string.Join("；", failures);
        return summary.Length <= 2000 ? summary : $"{summary[..1997]}…";
    }

    /// <summary>删除指定目标，并清理因此不再覆盖任何教室的任务；控制点删除与中控删除共用。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="targets">待删除的目标集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task RemoveTargetsAsync(
        ControlDbContext db,
        IReadOnlyCollection<ManualTaskTarget> targets,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return;
        }

        // 记录受影响任务，删除目标后统一检查是否已无任何目标。
        var taskIds = targets.Select(item => item.ManualTaskId).Distinct().ToArray();
        db.ManualTaskTargets.RemoveRange(targets);
        await db.SaveChangesAsync(cancellationToken);

        // 没有任何目标的任务无法再执行，随删除一起清理。
        var emptyTasks = await db.ManualTasks
            .Where(item => taskIds.Contains(item.Id) && !item.Targets.Any())
            .ToListAsync(cancellationToken);
        await DeleteTasksAsync(db, emptyTasks, cancellationToken);
    }

    /// <summary>删除任务及其全部执行记录与目标。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="tasks">待删除的任务集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task DeleteTasksAsync(
        ControlDbContext db,
        IReadOnlyCollection<ManualTask> tasks,
        CancellationToken cancellationToken)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        // 先按任务 ID 批量删除关联表，再删除任务本身，避免外键约束失败。
        var ids = tasks.Select(item => item.Id).ToArray();
        await db.ManualTaskExecutions
            .Where(item => ids.Contains(item.ManualTaskId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.ManualTaskTargets
            .Where(item => ids.Contains(item.ManualTaskId))
            .ExecuteDeleteAsync(cancellationToken);
        db.ManualTasks.RemoveRange(tasks);
        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>单个教室的下发结果。</summary>
public sealed record ManualTaskRunTargetResult(
    Guid TargetId,
    string RoomName,
    string JoinName,
    string Status,
    string? Error);

/// <summary>一次手动任务执行的结果与逐教室明细。</summary>
public sealed record ManualTaskRunResult(
    Guid RunId,
    string TaskName,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<ManualTaskRunTargetResult> Targets);
