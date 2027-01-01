using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>按教室批量下发手动任务脉冲、记录执行摘要并写入操作审计。</summary>
internal sealed class ManualTaskExecutor(
    IDbContextFactory<ControlDbContext> contextFactory,
    IControlCommandSender connectionService,
    AuditLogWriter auditLogWriter,
    ILogger logger)
{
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
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to write command audit log for manual task {TaskId}.",
                task.Id);
        }
    }

    /// <summary>构造单个教室的下发结果。</summary>
    private static ManualTaskRunTargetResult RunTargetResult(
        ManualTaskTarget target,
        string status,
        string? error) =>
        new(target.Id, target.RoomName, target.JoinName, status, error);

    /// <summary>汇总失败教室的错误信息，以分号连接并截断到 2000 字符以内。</summary>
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
}
