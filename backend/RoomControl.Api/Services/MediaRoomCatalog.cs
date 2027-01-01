using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>媒体服务访问教室目录的抽象；进程内模式直接查询核心数据库，独立媒体宿主通过内部 HTTP 查询核心 API。</summary>
public interface IMediaRoomCatalog
{
    /// <summary>按教室 ID 查询单个教室。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>教室实体；不存在时返回 null。</returns>
    Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken);

    /// <summary>按教室 ID 集合批量查询教室。</summary>
    /// <param name="roomIds">教室主键集合，允许重复。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到的教室列表；不保证与输入顺序一致。</returns>
    Task<IReadOnlyList<Room>> FindManyAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken);
}

/// <summary>基于核心数据库上下文的教室目录实现，每次查询创建独立只读上下文。</summary>
public sealed class MediaRoomCatalog(IDbContextFactory<ControlDbContext> contextFactory) : IMediaRoomCatalog
{
    /// <inheritdoc />
    public async Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Rooms.AsNoTracking()
            .Include(room => room.Cameras)
            .SingleOrDefaultAsync(room => room.Id == roomId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Room>> FindManyAsync(
        IEnumerable<Guid> roomIds,
        CancellationToken cancellationToken)
    {
        // 去重后为空时直接返回，避免无意义的数据库查询。
        var ids = roomIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Rooms.AsNoTracking()
            .Where(room => ids.Contains(room.Id))
            .ToListAsync(cancellationToken);
    }
}
