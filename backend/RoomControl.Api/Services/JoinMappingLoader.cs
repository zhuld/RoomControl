using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>定时任务与手动任务共用的控制点加载与数字类型校验。</summary>
internal static class JoinMappingLoader
{
    /// <summary>按 ID 批量加载控制点映射，并校验均为数字类型。</summary>
    /// <param name="contextFactory">数据库上下文工厂。</param>
    /// <param name="mappingIds">要加载的控制点映射 ID 列表。</param>
    /// <param name="owner">调用方标识，用于异常消息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>加载后的控制点映射列表，已包含中控与教室关联。</returns>
    /// <remarks>
    /// ID 列表为空抛出 <see cref="ArgumentException"/>；任一 ID 不存在抛出 <see cref="KeyNotFoundException"/>；
    /// 存在非数字类型控制点抛出 <see cref="ConflictException"/>。
    /// </remarks>
    public static async Task<List<JoinMapping>> LoadTaskMappingsAsync(
        IDbContextFactory<ControlDbContext> contextFactory,
        IReadOnlyList<Guid>? mappingIds,
        string owner,
        CancellationToken cancellationToken)
    {
        // 去重后至少需要一个控制点，否则任务无法下发。
        var ids = (mappingIds ?? []).Distinct().ToArray();
        if (ids.Length == 0)
        {
            throw new ArgumentException($"{owner}至少需要一个控制点。");
        }

        // 使用独立只读上下文加载映射及其中控、教室关联，避免跟踪实体污染调用方。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mappings = await db.JoinMappings.AsNoTracking()
            .Include(item => item.Controller)
            .ThenInclude(controller => controller.Room)
            .Where(item => ids.Contains(item.Id))
            .ToListAsync(cancellationToken);
        // 数量少于请求数说明有控制点被删除；任务只支持数字脉冲控制点。
        if (mappings.Count != ids.Length)
        {
            throw new KeyNotFoundException("控制点不存在，可能已被删除。");
        }
        if (mappings.Any(item => item.Kind != JoinKind.Digital))
        {
            throw new ConflictException($"{owner}需要数字控制点。");
        }

        return mappings;
    }
}
