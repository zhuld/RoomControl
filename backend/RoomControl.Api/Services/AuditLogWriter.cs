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
    private const int MaxBatchSize = 100;
    private const int MaxQueueLength = 10_000;

    private readonly IDbContextFactory<ControlDbContext> _dbContextFactory;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<PendingEntry> _queue = Channel.CreateBounded<PendingEntry>(
        new BoundedChannelOptions(MaxQueueLength)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly Lock _pumpLock = new();
    private Task? _pump;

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

    public async ValueTask DisposeAsync()
    {
        // 关闭写入端后，后台泵会把已排队记录写完再退出。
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

    private async Task WriteBatchAsync(List<PendingEntry> batch)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        db.AuditLogs.AddRange(batch.Select(item => item.Entry));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task WriteDirectAsync(AuditLog entry)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        db.AuditLogs.Add(entry);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return Sanitize(value);
        }

        var length = maxLength - 1;
        // 不要拆分代理项对，避免截断后产生无效的 UTF-16 文本。
        if (char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }
        return Sanitize(value[..length]) + "…";
    }

    /// <summary>移除控制字符（换行、回车、制表等），防止审计日志被跨行注入伪造。</summary>
    /// <param name="value">待净化的字符串。</param>
    /// <returns>移除控制字符后的字符串。</returns>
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

    private sealed class PendingEntry(AuditLog entry)
    {
        public AuditLog Entry { get; } = entry;

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
