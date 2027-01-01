using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// 写入审计记录；HTTP 请求与设备状态变化共用同一入口。
/// 并发写入先进入有界队列，再由后台任务合并为一次数据库提交，降低 SQLite 写锁争用。
/// </summary>
public sealed class AuditLogWriter : IAsyncDisposable
{
    /// <summary>每批合并提交的最大记录数。</summary>
    private const int MaxBatchSize = 100;
    /// <summary>有界队列容量；队列满时写入方等待后台泵消费，形成背压。</summary>
    private const int MaxQueueLength = 10_000;

    /// <summary>数据库上下文工厂。</summary>
    private readonly IDbContextFactory<ControlDbContext> _dbContextFactory;
    /// <summary>时间提供器，用于记录日志发生时间。</summary>
    private readonly TimeProvider _timeProvider;
    /// <summary>待落库记录的有界通道，多个写入方并发入队、仅后台泵单读者消费。</summary>
    private readonly Channel<PendingEntry> _queue = Channel.CreateBounded<PendingEntry>(
        new BoundedChannelOptions(MaxQueueLength)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    /// <summary>保护后台泵的惰性启动，确保只创建一个泵任务。</summary>
    private readonly Lock _pumpLock = new();
    /// <summary>后台泵任务；首次写入时启动，释放时等待其把队列排空。</summary>
    private Task? _pump;

    /// <summary>创建审计日志写入器。</summary>
    /// <param name="dbContextFactory">数据库上下文工厂。</param>
    /// <param name="timeProvider">时间提供器。</param>
    public AuditLogWriter(
        IDbContextFactory<ControlDbContext> dbContextFactory,
        TimeProvider timeProvider)
    {
        _dbContextFactory = dbContextFactory;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// 写入一条审计记录；返回的任务在记录真正落库后完成。
    /// 并发调用会被后台泵合并提交，单条调用不会额外增加等待时间。
    /// </summary>
    /// <param name="category">日志分类（认证、配置、控制等）。</param>
    /// <param name="action">可读操作描述。</param>
    /// <param name="target">操作对象描述，可为空字符串。</param>
    /// <param name="actor">操作者用户名或“系统/设备/匿名”。</param>
    /// <param name="statusCode">对应请求或操作的结果状态码。</param>
    /// <remarks>字段超长时按列上限截断并清洗控制字符，防止跨行注入；队列关闭时回退为直接写库。</remarks>
    public async Task WriteAsync(
        string category,
        string action,
        string target,
        string actor,
        int statusCode)
    {
        var entry = new AuditLog
        {
            Category = category,
            Action = Truncate(action, AuditLog.ActionMaxLength),
            Target = Truncate(target, AuditLog.TargetMaxLength),
            Actor = Truncate(actor, AuditLog.ActorMaxLength),
            StatusCode = statusCode,
            OccurredAtUtc = _timeProvider.GetUtcNow(),
        };

        // 每条记录携带独立的完成信号，由后台泵在整批提交后统一放行。
        var pending = new PendingEntry(entry);
        EnsurePumpStarted();
        try
        {
            await _queue.Writer.WriteAsync(pending);
        }
        catch (ChannelClosedException)
        {
            // 停机期间队列已关闭时直接写入，尽量保留审计记录。
            await WriteDirectAsync(entry);
            return;
        }

        await pending.Completion.Task;
    }

    /// <summary>关闭写入端并等待已排队的审计记录全部落库，随后后台泵退出。</summary>
    public async ValueTask DisposeAsync()
    {
        // 关闭写入端后，后台泵会把已排队记录写完再退出；后续写入会走直接落库分支。
        _queue.Writer.TryComplete();
        var pump = _pump;
        if (pump is not null)
        {
            try
            {
                await pump;
            }
            catch
            {
                // 停机路径不向外抛异常；失败批次已由调用方各自感知。
            }
        }
    }

    /// <summary>确保后台合并写入任务只启动一次；双重检查避免每次写入都争用锁。</summary>
    private void EnsurePumpStarted()
    {
        if (_pump is not null)
        {
            return;
        }

        lock (_pumpLock)
        {
            _pump ??= Task.Run(PumpAsync);
        }
    }

    /// <summary>后台泵：不断从队列批量取出记录提交数据库，并把成功或失败结果回传给等待方。</summary>
    private async Task PumpAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync())
            {
                var batch = new List<PendingEntry>(MaxBatchSize);
                while (batch.Count < MaxBatchSize && _queue.Reader.TryRead(out var item))
                {
                    batch.Add(item);
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                try
                {
                    await WriteBatchAsync(batch);
                    foreach (var item in batch)
                    {
                        item.Completion.TrySetResult();
                    }
                }
                catch (Exception exception)
                {
                    // 整批失败时把异常分发给批内每个调用方，由各自决定记录日志或重试。
                    foreach (var item in batch)
                    {
                        item.Completion.TrySetException(exception);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            // 泵异常退出时释放所有等待者，避免调用方永久等待。
            while (_queue.Reader.TryRead(out var item))
            {
                item.Completion.TrySetException(exception);
            }
        }
    }

    /// <summary>把一批待写入记录放入独立数据库上下文一次性提交，减少写锁次数。</summary>
    /// <param name="batch">同一批次的待写入条目。</param>
    private async Task WriteBatchAsync(List<PendingEntry> batch)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        db.AuditLogs.AddRange(batch.Select(item => item.Entry));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>停机阶段队列已关闭时的兜底写入，直接单条落库。</summary>
    /// <param name="entry">待写入的审计记录。</param>
    private async Task WriteDirectAsync(AuditLog entry)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        db.AuditLogs.Add(entry);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>按数据库列最大长度截断字符串，截断时以省略号结尾。</summary>
    /// <param name="value">原始文本。</param>
    /// <param name="maxLength">允许的最大字符数。</param>
    /// <returns>清洗控制字符并截断后的文本。</returns>
    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return Sanitize(value);
        }

        // 预留一个字符位置给省略号。
        var length = maxLength - 1;
        // 不要拆分代理项对，避免截断后产生无效的 UTF-16 文本。
        if (char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }
        return Sanitize(value[..length]) + "…";
    }

    /// <summary>删除控制字符（换行、回车、制表等），防止审计日志被跨行注入伪造。</summary>
    /// <param name="value">待净化的字符串。</param>
    /// <returns>删除控制字符后的字符串。</returns>
    private static string Sanitize(string value)
    {
        var result = value;
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                result = result.Replace(ch, ' ');
            }
        }
        return result;
    }

    /// <summary>一条等待合并提交的审计记录及其完成信号，供调用方等待真实落库。</summary>
    private sealed class PendingEntry(AuditLog entry)
    {
        /// <summary>待写入的审计记录实体。</summary>
        public AuditLog Entry { get; } = entry;

        /// <summary>记录落库成功或失败后完成的信号；异步延续不占用后台泵线程。</summary>
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
