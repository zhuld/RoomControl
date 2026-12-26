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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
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
    /// <returns>创建后的手动任务。</returns>
    public async Task<ManualTask> CreateAsync(
        IReadOnlyList<Guid>? mappingIds,
        string name,
        bool confirmBeforeRun,
        CancellationToken cancellationToken)
    {
        // mappings：保存mappings值。
        var mappings = await LoadMappingsAsync(mappingIds, cancellationToken);
        // normalizedName：保存名称。
        var normalizedName = NormalizeName(name);
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 手动任务显示为总览按钮，重名会让按钮无法区分。
        if (await db.ManualTasks.AnyAsync(item => item.Name == normalizedName, cancellationToken))
        {
            throw new ConflictException($"手动任务「{normalizedName}」已存在，请使用其他名称。");
        }

        // task：新创建的 当前待执行或正在执行的任务。
        var task = new ManualTask
        {
            Name = normalizedName,
            JoinName = mappings[0].Name,
            ConfirmBeforeRun = confirmBeforeRun,
            SortOrder = (await db.ManualTasks.MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1
        };
        // mapping：当前循环迭代出的元素。
        foreach (var mapping in mappings)
        {
            task.Targets.Add(NewTarget(task.Id, mapping));
        }
        db.ManualTasks.Add(task);
        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(db, task.Id, cancellationToken);
    }

    /// <summary>更新Update。</summary>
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
    public async Task<ManualTask> UpdateAsync(
        Guid taskId,
        IReadOnlyList<Guid>? mappingIds,
        string name,
        bool confirmBeforeRun,
        int? expectedVersion,
        CancellationToken cancellationToken)
    {
        // mappings：保存mappings值。
        var mappings = await LoadMappingsAsync(mappingIds, cancellationToken);
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await db.ManualTasks
            .SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken)
            ?? throw new KeyNotFoundException("手动任务不存在，可能已被删除。");
        if (expectedVersion is { } version && version != task.Version)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }

        // normalizedName：保存名称。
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
        // mapping：当前循环迭代出的元素。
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
    public async Task DeleteAsync(Guid taskId, int? expectedVersion, CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await db.ManualTasks.SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken)
            ?? throw new KeyNotFoundException("手动任务不存在，可能已被删除。");
        if (expectedVersion is { } version && version != task.Version)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }
        await DeleteTasksAsync(db, [task], cancellationToken);
    }

    /// <summary>按提交的完整顺序重排全部任务，让总览按钮与设置页列表保持一致。</summary>
    /// <param name="taskIds">按期望顺序排列的任务 ID 列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ReorderAsync(IReadOnlyList<Guid>? taskIds, CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // tasks：保存tasks值。
        var tasks = await db.ManualTasks.ToListAsync(cancellationToken);
        if (tasks.Count == 0)
        {
            throw new KeyNotFoundException("还没有手动任务。");
        }

        // requestedIds：保存requested Ids值。
        var requestedIds = taskIds ?? [];
        if (requestedIds.Count != tasks.Count ||
            requestedIds.Distinct().Count() != tasks.Count ||
            requestedIds.Any(id => tasks.All(task => task.Id != id)))
        {
            throw new ArgumentException("排序必须包含全部手动任务且不能重复。");
        }

        // byId：by Id唯一标识。
        var byId = tasks.ToDictionary(task => task.Id);
        // index：循环使用的局部状态或迭代变量。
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
    public async Task<IReadOnlyList<ManualTaskExecution>> GetExecutionsAsync(
        Guid taskId,
        CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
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
    /// <returns>手动任务执行结果。</returns>
    public async Task<ManualTaskRunResult> RunAsync(
        Guid taskId,
        string actor,
        CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await db.ManualTasks.AsNoTracking()
            .Include(item => item.Targets)
            .ThenInclude(target => target.JoinMapping)
            .SingleOrDefaultAsync(item => item.Id == taskId, cancellationToken)
            ?? throw new KeyNotFoundException("手动任务不存在，可能已被删除。");
        if (task.Targets.Count == 0)
        {
            throw new ConflictException("手动任务没有可执行的控制点，请先编辑任务。");
        }

        // startedAt：操作实际开始的时间。
        var startedAt = DateTimeOffset.UtcNow;
        // results：新创建的 本次操作产生的结果集合。
        var results = new List<ManualTaskRunTargetResult>(task.Targets.Count);
        // target：当前循环迭代出的元素。
        foreach (var target in task.Targets.OrderBy(item => item.RoomName, StringComparer.Ordinal))
        {
            if (target.JoinMappingId is not { } mappingId)
            {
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

            // sendJoinNumber：保存send Join Number值。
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
            // exception：当前捕获并用于诊断的异常对象。
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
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

        // succeededCount：succeeded Count数量。
        var succeededCount = results.Count(item => item.Status == "Succeeded");
        // failedCount：failed Count数量。
        var failedCount = results.Count - succeededCount;
        // completedAt：保存completed At值。
        var completedAt = DateTimeOffset.UtcNow;
        // execution：保存execution值。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // targets：保存targets值。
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // mappingIds：保存mapping Ids值。
        var mappingIds = await db.JoinMappings.AsNoTracking()
            .Where(item => item.ControllerId == controllerId)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        if (mappingIds.Count == 0)
        {
            return;
        }

        // targets：保存targets值。
        var targets = await db.ManualTaskTargets
            .Where(item => item.JoinMappingId != null && mappingIds.Contains(item.JoinMappingId.Value))
            .ToListAsync(cancellationToken);
        await RemoveTargetsAsync(db, targets, cancellationToken);
    }

    /// <summary>操作记录是旁路留痕：写入失败只记服务端日志，不影响其余教室继续下发。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to write command audit log for manual task {TaskId}.",
                task.Id);
        }
    }

    /// <summary>获取Get。</summary>
    private static async Task<ManualTask> GetAsync(
        ControlDbContext db,
        Guid taskId,
        CancellationToken cancellationToken) =>
        await db.ManualTasks.AsNoTracking()
            .Include(task => task.Targets)
            .ThenInclude(target => target.JoinMapping)
            .ThenInclude(mapping => mapping!.Controller)
            .SingleAsync(task => task.Id == taskId, cancellationToken);

    /// <summary>加载Mappings。</summary>
    private async Task<List<JoinMapping>> LoadMappingsAsync(
        IReadOnlyList<Guid>? mappingIds,
        CancellationToken cancellationToken)
    {
        // mappings：保存mappings值。
        var mappings = await JoinMappingLoader.LoadTaskMappingsAsync(
            contextFactory, mappingIds, "手动任务", cancellationToken);

        // 一个按钮只对应一个控制点；多间教室必须使用同名控制点。
        if (mappings.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            throw new ArgumentException("一个手动任务只能对应同名控制点，请调整教室范围。");
        }

        // mappings：保存mappings值。
        return mappings;
    }

    /// <summary>运行Target Result。</summary>
    private static ManualTaskRunTargetResult RunTargetResult(ManualTaskTarget target, string status, string? error) =>
        new(target.Id, target.RoomName, target.JoinName, status, error);

    /// <summary>执行New Target的具体处理。</summary>
    private static ManualTaskTarget NewTarget(Guid taskId, JoinMapping mapping) =>
        new()
        {
            ManualTaskId = taskId,
            JoinMappingId = mapping.Id,
            RoomName = mapping.Controller.Room.Name,
            JoinName = mapping.Name
        };

    /// <summary>规范化Name并更新对象状态。</summary>
    private static string NormalizeName(string? name)
    {
        // trimmed：保存trimmed值。
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > 120)
        {
            throw new ArgumentException("手动任务名称必填且不能超过 120 个字符。");
        }

        // trimmed：保存trimmed值。
        return trimmed;
    }

    /// <summary>执行Format Error Summary的具体处理。</summary>
    private static string? FormatErrorSummary(IEnumerable<ManualTaskRunTargetResult> results)
    {
        // failures：保存failures值。
        var failures = results
            .Where(item => item.Status == "Failed")
            .Select(item => $"{item.RoomName}：{item.Error ?? "发送失败"}")
            .ToArray();
        if (failures.Length == 0)
        {
            return null;
        }

        // summary：保存summary值。
        var summary = string.Join("；", failures);
        return summary.Length <= 2000 ? summary : $"{summary[..1997]}…";
    }

    // 删除目标后清理不再覆盖任何教室的任务；控制点删除与中控删除共用。
    private static async Task RemoveTargetsAsync(
        ControlDbContext db,
        IReadOnlyCollection<ManualTaskTarget> targets,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return;
        }

        // taskIds：保存task Ids值。
        var taskIds = targets.Select(item => item.ManualTaskId).Distinct().ToArray();
        db.ManualTaskTargets.RemoveRange(targets);
        await db.SaveChangesAsync(cancellationToken);

        // emptyTasks：保存empty Tasks值。
        var emptyTasks = await db.ManualTasks
            .Where(item => taskIds.Contains(item.Id) && !item.Targets.Any())
            .ToListAsync(cancellationToken);
        await DeleteTasksAsync(db, emptyTasks, cancellationToken);
    }

    /// <summary>执行删除Tasks处理。</summary>
    private static async Task DeleteTasksAsync(
        ControlDbContext db,
        IReadOnlyCollection<ManualTask> tasks,
        CancellationToken cancellationToken)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        // ids：保存ids值。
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
