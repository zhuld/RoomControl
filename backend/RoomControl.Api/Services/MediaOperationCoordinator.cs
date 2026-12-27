namespace RoomControl.Api.Services;

public sealed class MediaOperationCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task WaitAsync(CancellationToken cancellationToken) => _gate.WaitAsync(cancellationToken);

    public void Release() => _gate.Release();

    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
