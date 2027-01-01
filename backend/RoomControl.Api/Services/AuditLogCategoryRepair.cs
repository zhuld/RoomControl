using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;

namespace RoomControl.Api.Services;

/// <summary>启动时按当前分类规则修正旧版审计记录的历史分类。</summary>
public static class AuditLogCategoryRepair
{
    /// <summary>重新分类仍以「方法 + 路由」保存的历史记录，返回更新的记录条数。</summary>
    /// <param name="db">核心数据库上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>分类被修正的记录条数。</returns>
    /// <remarks>新记录在写入时已按当前规则分类，仅早期保存接口模板的记录可能需要修正。</remarks>
    public static async Task<int> RepairLegacyCategoriesAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        // 只读取仍包含「 /api/」的历史接口动作，避免扫描大量已保存中文操作名的记录。
        var legacyActions = await db.AuditLogs.AsNoTracking()
            .Where(log => log.Action.Contains(" /api/"))
            .Select(log => log.Action)
            .Distinct()
            .ToListAsync(cancellationToken);

        var updated = 0;
        foreach (var action in legacyActions)
        {
            if (!TryGetRoute(action, out var route))
            {
                continue;
            }
            var expectedCategory = AuditRequestClassifier.GetCategory(route);
            updated += await db.AuditLogs
                .Where(log => log.Action == action && log.Category != expectedCategory)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(log => log.Category, expectedCategory),
                    cancellationToken);
        }
        return updated;
    }

    /// <summary>从旧版动作文本中提取请求路由；通配回退路由丢失了真实路径，不参与修正。</summary>
    /// <param name="action">历史动作文本，形如 <c>POST /api/...</c>，可能附带明细。</param>
    /// <param name="route">提取出的规范化路由。</param>
    /// <returns>可识别路由时返回 <c>true</c>。</returns>
    private static bool TryGetRoute(string action, out string route)
    {
        route = string.Empty;
        var separator = action.IndexOf(' ');
        if (separator <= 0)
        {
            return false;
        }
        var method = action[..separator];
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE"))
        {
            return false;
        }

        var remainder = action[(separator + 1)..];
        // 旧记录可能在路由后附带 Join 编号等明细，路径自身不含空格。
        var detailSeparator = remainder.IndexOf(' ');
        var candidate = detailSeparator < 0 ? remainder : remainder[..detailSeparator];
        if (!candidate.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("{**", StringComparison.Ordinal))
        {
            return false;
        }
        route = candidate;
        return true;
    }
}
