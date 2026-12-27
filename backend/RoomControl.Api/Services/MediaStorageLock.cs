namespace RoomControl.Api.Services;

public sealed class MediaStorageLock(SingleInstanceLock inner) : IDisposable
{
    public void Dispose() => inner.Dispose();
}
