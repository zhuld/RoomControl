using System.Net.Http.Json;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Media.Host;

/// <summary>
/// 基于 HTTP 的远程教室目录实现，供媒体宿主从核心 API 获取教室信息。
/// </summary>
/// <remarks>
/// 通过内部 HMAC 签名 HTTP 接口调用核心服务的 <c>internal/media/v1/rooms</c> 端点，
/// 支持单教室查询与分批多教室查询（每批最多 1000 个教室 ID）。
/// </remarks>
public sealed class RemoteMediaRoomCatalog(HttpClient client) : IMediaRoomCatalog
{
    /// <summary>
    /// 根据教室 ID 查询单个教室信息。
    /// </summary>
    /// <param name="roomId">教室唯一标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>教室信息；不存在时返回 <c>null</c>。</returns>
    public async Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken) =>
        (await FindAsync([roomId], true, cancellationToken)).SingleOrDefault();

    /// <summary>
    /// 根据多个教室 ID 批量查询教室信息。
    /// </summary>
    /// <param name="roomIds">教室 ID 集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>匹配的教室信息只读列表。</returns>
    public async Task<IReadOnlyList<Room>> FindManyAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken)
    {
        var ids = roomIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        var rooms = new List<Room>();
        // 分批查询，每批最多 1000 个 ID，避免单次请求过大。
        foreach (var batch in ids.Chunk(1000))
            rooms.AddRange(await FindAsync(batch, false, cancellationToken));
        return rooms;
    }

    /// <summary>
    /// 调用核心服务的教室目录接口获取教室信息。
    /// </summary>
    /// <param name="roomIds">教室 ID 数组。</param>
    /// <param name="includeCredentials">是否包含设备凭据等敏感信息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>教室信息数组。</returns>
    /// <exception cref="InvalidOperationException">核心服务返回空响应时抛出。</exception>
    private async Task<Room[]> FindAsync(Guid[] roomIds, bool includeCredentials, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("internal/media/v1/rooms",
            new MediaCatalogRequest(roomIds, includeCredentials), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Room[]>(cancellationToken)
            ?? throw new InvalidOperationException("核心服务返回空的教室信息。");
    }
}

/// <summary>
/// 媒体宿主的摄像头密码保护器（占位实现）。
/// </summary>
/// <remarks>
/// 媒体宿主独立进程不直接持有摄像头密码加密密钥，因此不支持加密保护，
/// 所有存储的密码均按明文透传。
/// </remarks>
public sealed class MediaHostCameraSecretProtector : ICameraSecretProtector
{
    /// <summary>
    /// 不支持加密操作。
    /// </summary>
    /// <param name="plaintext">明文。</param>
    /// <exception cref="NotSupportedException">始终抛出。</exception>
    public string Protect(string plaintext) => throw new NotSupportedException();

    /// <summary>
    /// 始终返回 <c>false</c>，表示媒体宿主不使用加密存储。
    /// </summary>
    /// <param name="stored">存储值。</param>
    public bool IsProtected(string stored) => false;

    /// <summary>
    /// 原样返回存储值，视为明文。
    /// </summary>
    /// <param name="stored">存储值。</param>
    /// <returns>原始字符串。</returns>
    public string Unprotect(string stored) => stored;
}
