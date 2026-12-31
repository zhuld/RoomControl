namespace RoomControl.Api.Services;

/// <summary>媒体存储操作的进程内互斥协调器，用容量为 1 的信号量串行化需要独占访问的录像、备份等操作。</summary>
public sealed class MediaOperationCoordinator : IDisposable
{
    /// <summary>容量为 1 的信号量保证任一时刻只有一个独占操作执行。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>异步获取独占锁；取消令牌可中止等待。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>获取锁后完成的任务。</returns>
    /// <remarks>成功获取后调用方必须在 finally 中调用 <see cref="Release"/>，否则后续操作会永久等待。</remarks>
    public Task WaitAsync(CancellationToken cancellationToken) => _gate.WaitAsync(cancellationToken);

    /// <summary>释放独占锁。</summary>
    /// <remarks>未持有锁时重复释放会抛出 <see cref="SemaphoreFullException"/>。</remarks>
    public void Release() => _gate.Release();

    /// <summary>在独占锁内执行异步操作并返回结果。</summary>
    /// <typeparam name="T">操作结果类型。</typeparam>
    /// <param name="action">需要独占执行的异步操作。</param>
    /// <param name="cancellationToken">获取锁时使用的取消令牌。</param>
    /// <returns>操作的返回值。</returns>
    /// <remarks>仅串行化本进程内通过同一协调器实例的操作；无论操作成功或抛异常都会在 finally 中释放锁。</remarks>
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

    /// <summary>释放内部信号量；之后不可再使用该协调器。</summary>
    public void Dispose() => _gate.Dispose();
}
