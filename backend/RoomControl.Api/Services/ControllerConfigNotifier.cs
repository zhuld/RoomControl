namespace RoomControl.Api.Services;

/// <summary>
/// 通知连接管理器立即对齐中控配置，避免每次变更都等待固定轮询周期。
/// 只保留一个待处理信号：短时间内的多次配置变更合并为一次对齐。
/// </summary>
public sealed class ControllerConfigNotifier
{
    /// <summary>容量为 1 的信号量：0 表示无待处理通知，1 表示已排队一次配置对齐。</summary>
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>请求连接管理器重新读取配置；重复调用会合并。</summary>
    public void Notify()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已有未处理信号，本次变更会被同一轮对齐读取。
        }
    }

    /// <summary>等待下一次配置变更信号。</summary>
    public Task WaitAsync(CancellationToken cancellationToken) => _signal.WaitAsync(cancellationToken);
}
