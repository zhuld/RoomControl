using Microsoft.Extensions.Caching.Memory;

namespace RoomControl.Api.Services;

/// <summary>提供Recording Preview Service的业务操作与状态协调。</summary>
/// <summary>执行Recording Preview Service的具体处理。</summary>
public sealed class RecordingPreviewService(ILogger<RecordingPreviewService> logger) : IDisposable
{
    /// <summary>表示Cached Index相关的数据和职责。</summary>
    /// <summary>执行Cached Index的具体处理。</summary>
    private sealed record CachedIndex(RecordingPreviewIndex.Index? Value);
    /// <summary>保存所属实例的cache状态。</summary>
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 });
    /// <summary>保存所属实例的index Gate状态。</summary>
    private readonly SemaphoreSlim _indexGate = new(1, 1);

    /// <summary>打开Open。</summary>
    public async Task<Stream> OpenAsync(string path, CancellationToken cancellationToken)
    {
        // file：新创建的 本次读取或写入的文件。
        var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            // length：保存length值。
            var length = file.Length;
            // modified：保存modified值。
            var modified = File.GetLastWriteTimeUtc(path);
            // key：用于查找、加密或签名的键。
            var key = (path, length, modified);
            if (!_cache.TryGetValue(key, out CachedIndex? cached))
            {
                await _indexGate.WaitAsync(cancellationToken);
                try
                {
                    if (!_cache.TryGetValue(key, out cached))
                    {
                        // index：集合或缓冲区中的位置。
                        RecordingPreviewIndex.Index? index;
                        try
                        {
                            index = RecordingPreviewIndex.Create(file, cancellationToken);
                        }
                        // exception：当前捕获并用于诊断的异常对象。
                        catch (InvalidDataException exception)
                        {
                            logger.LogInformation("录像不适合生成预览索引，使用原文件：{Reason}", exception.Message);
                            index = null;
                        }
                        if (file.Length != length || File.GetLastWriteTimeUtc(path) != modified)
                            throw new IOException("录像文件在读取期间发生变化，请重试。");
                        cached = new CachedIndex(index);
                        _cache.Set(key, cached, new MemoryCacheEntryOptions
                        {
                            Size = 1,
                            SlidingExpiration = TimeSpan.FromMinutes(30)
                        });
                    }
                }
                finally
                {
                    _indexGate.Release();
                }
            }
            file.Position = 0;
            return cached!.Value is { } result
                ? new IndexedRecordingStream(file, result.Offset, result.Bytes)
                : file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    /// <summary>释放Dispose。</summary>
    public void Dispose()
    {
        _cache.Dispose();
        _indexGate.Dispose();
    }
}

/// <summary>表示Indexed Recording Stream相关的数据和职责。</summary>
/// <summary>执行Indexed Recording Stream的具体处理。</summary>
internal sealed class IndexedRecordingStream(FileStream file, long indexOffset, byte[] index) : Stream
{
    /// <summary>保存所属实例的position状态。</summary>
    private long _position;
    /// <summary>获取或设置CanRead的当前值。</summary>
    public override bool CanRead => file.CanRead;
    /// <summary>获取或设置CanSeek的当前值。</summary>
    public override bool CanSeek => file.CanSeek;
    /// <summary>获取或设置CanWrite的当前值。</summary>
    public override bool CanWrite => false;
    /// <summary>获取或设置Length的当前值。</summary>
    public override long Length => checked(file.Length + index.Length);
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>读取Read并返回结果。</summary>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <summary>读取Read并返回结果。</summary>
    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty || Position >= Length) return 0;
        if (Position >= indexOffset && Position < indexOffset + index.Length)
        {
            // count：本次计算得到的数量。
            var count = (int)Math.Min(buffer.Length, indexOffset + index.Length - Position);
            index.AsSpan((int)(Position - indexOffset), count).CopyTo(buffer);
            Position += count;
            // count：本次计算得到的数量。
            return count;
        }
        file.Position = Position < indexOffset ? Position : Position - index.Length;
        // limit：保存limit值。
        var limit = Position < indexOffset ? Math.Min(buffer.Length, indexOffset - Position) : buffer.Length;
        // read：保存read值。
        var read = file.Read(buffer[..(int)limit]);
        Position += read;
        // read：保存read值。
        return read;
    }

    /// <summary>读取Read并返回结果。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || Position >= Length) return 0;
        if (Position >= indexOffset && Position < indexOffset + index.Length)
        {
            // count：本次计算得到的数量。
            var count = (int)Math.Min(buffer.Length, indexOffset + index.Length - Position);
            index.AsMemory((int)(Position - indexOffset), count).CopyTo(buffer);
            Position += count;
            // count：本次计算得到的数量。
            return count;
        }
        file.Position = Position < indexOffset ? Position : Position - index.Length;
        // limit：保存limit值。
        var limit = Position < indexOffset ? Math.Min(buffer.Length, indexOffset - Position) : buffer.Length;
        // read：保存read值。
        var read = await file.ReadAsync(buffer[..(int)limit], cancellationToken);
        Position += read;
        // read：保存read值。
        return read;
    }

    /// <summary>执行Seek的具体处理。</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        // Position：保存Position值。
        return Position;
    }

    /// <summary>释放Dispose。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) file.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>释放Dispose。</summary>
    public override async ValueTask DisposeAsync()
    {
        await file.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>执行Flush的具体处理。</summary>
    public override void Flush() => throw new NotSupportedException();
    /// <summary>设置Length。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <summary>将Write写入目标。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
