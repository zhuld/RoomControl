using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>读取、保存日志保留天数，并按保留策略清理过期记录。</summary>
public sealed class AuditLogRetentionService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> dbContextFactory,
    /// <summary>时间提供器。</summary>
    TimeProvider timeProvider)
{
    /// <summary>允许配置的最大保留天数（约 10 年）。</summary>
    public const int MaxRetentionDays = 3650;

    /// <summary>读取日志保留天数；未保存过设置时返回默认值，0 表示永久保留。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>保留天数。</returns>
    public async Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
        return settings?.LogRetentionDays ?? SiteSettings.DefaultLogRetentionDays;
    }

    /// <summary>保存日志保留天数；0 表示永久保留。</summary>
    /// <param name="retentionDays">保留天数，范围 0–<see cref="MaxRetentionDays"/>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ArgumentException">保留天数超出允许范围。</exception>
    public async Task SetRetentionDaysAsync(int retentionDays, CancellationToken cancellationToken)
    {
        if (retentionDays is < 0 or > MaxRetentionDays)
        {
            throw new ArgumentException($"日志保留天数需在 0–{MaxRetentionDays} 天之间，0 表示永久保留。");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // 单例设置不存在时首次写入会创建记录，其余字段保持默认值。
        var settings = await db.SiteSettings
            .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
        if (settings is null)
        {
            settings = new SiteSettings { Id = SiteSettings.SingletonId };
            db.SiteSettings.Add(settings);
        }

        settings.LogRetentionDays = retentionDays;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>删除早于保留天数的记录并返回删除条数；永久保留时不做清理。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实际删除的记录条数。</returns>
    /// <remarks>使用 <c>ExecuteDeleteAsync</c> 直接在数据库端删除，不把日志实体加载到内存。</remarks>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        var retentionDays = await GetRetentionDaysAsync(cancellationToken);
        if (retentionDays <= 0)
        {
            return 0;
        }

        // 发生时间严格早于该截止时刻的记录视为过期。
        var cutoff = timeProvider.GetUtcNow().AddDays(-retentionDays);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.AuditLogs
            .Where(log => log.OccurredAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }
}
