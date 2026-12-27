using System.Net.Http.Json;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Media.Host;

public sealed class RemoteMediaRoomCatalog(HttpClient client) : IMediaRoomCatalog
{
    public async Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken) =>
        (await FindAsync([roomId], true, cancellationToken)).SingleOrDefault();

    public async Task<IReadOnlyList<Room>> FindManyAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken)
    {
        var ids = roomIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        var rooms = new List<Room>();
        foreach (var batch in ids.Chunk(1000))
            rooms.AddRange(await FindAsync(batch, false, cancellationToken));
        return rooms;
    }

    private async Task<Room[]> FindAsync(Guid[] roomIds, bool includeCredentials, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("internal/media/v1/rooms",
            new MediaCatalogRequest(roomIds, includeCredentials), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Room[]>(cancellationToken)
            ?? throw new InvalidOperationException("核心服务返回空的教室信息。");
    }
}

public sealed class MediaHostCameraSecretProtector : ICameraSecretProtector
{
    public string Protect(string plaintext) => throw new NotSupportedException();
    public bool IsProtected(string stored) => false;
    public string Unprotect(string stored) => stored;
}
