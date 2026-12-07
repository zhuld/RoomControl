using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>自动任务与手动任务共用的控制点加载与数字类型校验。</summary>
internal static class JoinMappingLoader
{
    public static async Task<List<JoinMapping>> LoadTaskMappingsAsync(
        IDbContextFactory<ControlDbContext> contextFactory,
        IReadOnlyList<Guid>? mappingIds,
        string owner,
        CancellationToken cancellationToken)
    {
        var ids = (mappingIds ?? []).Distinct().ToArray();
        if (ids.Length == 0)
        {
            throw new ArgumentException($"{owner}至少需要一个控制点。");
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mappings = await db.JoinMappings.AsNoTracking()
            .Include(item => item.Controller)
            .ThenInclude(controller => controller.Room)
            .Where(item => ids.Contains(item.Id))
            .ToListAsync(cancellationToken);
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
