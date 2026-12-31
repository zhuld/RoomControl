namespace RoomControl.Api.Services;

/// <summary>媒体数据库单实例锁的 DI 包装，确保同一媒体库文件只被一个进程写入；随应用停止释放底层锁文件句柄。</summary>
public sealed class MediaStorageLock(SingleInstanceLock inner) : IDisposable
{
    /// <summary>释放底层单实例锁，允许后续进程获取媒体库写权限。</summary>
    public void Dispose() => inner.Dispose();
}
