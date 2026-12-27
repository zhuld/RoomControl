using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

public interface IMediaRoomCatalog
{
    Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Room>> FindManyAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken);
}

public sealed class MediaRoomCatalog(IDbContextFactory<ControlDbContext> contextFactory) : IMediaRoomCatalog
{
    public async Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Rooms.AsNoTracking()
            .SingleOrDefaultAsync(room => room.Id == roomId, cancellationToken);
    }

    public async Task<IReadOnlyList<Room>> FindManyAsync(
        IEnumerable<Guid> roomIds,
        CancellationToken cancellationToken)
    {
        var ids = roomIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Rooms.AsNoTracking()
            .Where(room => ids.Contains(room.Id))
            .ToListAsync(cancellationToken);
    }
}
