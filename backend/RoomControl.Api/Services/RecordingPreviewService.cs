using Microsoft.Extensions.Caching.Memory;

namespace RoomControl.Api.Services;

/// <summary>为录像预览提供支持虚拟 sidx 索引的只读流，优化播放器的拖动与分段加载。</summary>
/// <remarks>索引按文件路径、长度和修改时间缓存；不支持的 MP4 直接回退为原文件流，不修改录像文件。</remarks>
public sealed class RecordingPreviewService(ILogger<RecordingPreviewService> logger) : IDisposable
{
    /// <summary>缓存的索引结果；Value 为 null 表示该录像不适合生成索引，应直接返回原文件。</summary>
    private sealed record CachedIndex(RecordingPreviewIndex.Index? Value);
    /// <summary>按路径、长度和修改时间缓存的预览索引，最多 64 条，30 分钟滑动过期。</summary>
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 });
    /// <summary>串行化索引生成，避免并发请求重复解析同一文件；缓存命中无需加锁。</summary>
    private readonly SemaphoreSlim _indexGate = new(1, 1);

    /// <summary>打开录像文件并尽可能在 moov 后插入虚拟 sidx 索引。</summary>
    /// <param name="path">录像文件完整路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>带虚拟索引的只读流；格式不受支持时为原始文件流。</returns>
    /// <exception cref="IOException">文件在索引生成期间发生变化或无法读取时抛出。</exception>
    public async Task<Stream> OpenAsync(string path, CancellationToken cancellationToken)
    {
        // 以共享读方式打开，允许 MediaMTX 继续写入或删除当前分片。
        var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            // 缓存键包含文件长度与最后修改时间，文件被重写或追加后自动失效。
            var length = file.Length;
            var modified = File.GetLastWriteTimeUtc(path);
            // 三元组确保同一路径被替换后不会误用旧索引。
            var key = (path, length, modified);
            if (!_cache.TryGetValue(key, out CachedIndex? cached))
            {
                await _indexGate.WaitAsync(cancellationToken);
                try
                {
                    // 双重检查：等待锁期间其他请求可能已生成同一索引。
                    if (!_cache.TryGetValue(key, out cached))
                    {
                        RecordingPreviewIndex.Index? index;
                        try
                        {
                            index = RecordingPreviewIndex.Create(file, cancellationToken);
                        }
                        // InvalidDataException 表示格式不受支持，属于可降级情形。
                        catch (InvalidDataException exception)
                        {
                            logger.LogInformation("录像不适合生成预览索引，使用原文件：{Reason}", exception.Message);
                            index = null;
                        }
                        // 生成索引期间录像仍在追加时结果不可靠，丢弃并提示重试。
                        if (file.Length != length || File.GetLastWriteTimeUtc(path) != modified)
                            throw new IOException("录像文件在读取期间发生变化，请重试。");
                        cached = new CachedIndex(index);
                        // 空索引结果同样缓存，避免对同一不支持文件反复解析。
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
            // 索引生成会移动文件指针，返回前复位到文件开头。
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

    /// <summary>释放索引缓存与索引生成信号量。</summary>
    public void Dispose()
    {
        _cache.Dispose();
        _indexGate.Dispose();
    }
}

/// <summary>在原始 MP4 文件 moov 之后虚拟插入 sidx 的只读流。</summary>
/// <remarks>对外呈现的长度与位置包含索引字节，索引区间由内存提供，其余区间映射到底层文件，不修改磁盘文件。</remarks>
internal sealed class IndexedRecordingStream(FileStream file, long indexOffset, byte[] index) : Stream
{
    /// <summary>当前虚拟流中的读取位置。</summary>
    private long _position;
    /// <summary>底层录像文件是否可读。</summary>
    public override bool CanRead => file.CanRead;
    /// <summary>是否支持定位；与底层文件一致。</summary>
    public override bool CanSeek => file.CanSeek;
    /// <summary>只读流，不支持写入。</summary>
    public override bool CanWrite => false;
    /// <summary>虚拟流总长度：原文件长度加上插入的 sidx 字节数。</summary>
    public override long Length => checked(file.Length + index.Length);
    /// <summary>当前虚拟读取位置，必须为非负值。</summary>
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>从当前虚拟位置读取字节；索引区间由内存提供，其余映射到底层文件。</summary>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <summary>从当前虚拟位置读取字节；索引区间由内存提供，其余映射到底层文件。</summary>
    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty || Position >= Length) return 0;
        if (Position >= indexOffset && Position < indexOffset + index.Length)
        {
            // 当前请求落在虚拟 sidx 区间：直接从内存复制，并限制在索引长度内。
            var count = (int)Math.Min(buffer.Length, indexOffset + index.Length - Position);
            index.AsSpan((int)(Position - indexOffset), count).CopyTo(buffer);
            Position += count;
            // 返回本次从索引复制的字节数。
            return count;
        }
        // 虚拟位置越过索引后需减去索引长度，再映射到底层文件偏移。
        file.Position = Position < indexOffset ? Position : Position - index.Length;
        // 遇到索引起点前最多读到索引插入位置，避免越过索引区间。
        var limit = Position < indexOffset ? Math.Min(buffer.Length, indexOffset - Position) : buffer.Length;
        var read = file.Read(buffer[..(int)limit]);
        Position += read;
        // 更新虚拟位置并返回本次实际读取字节数。
        return read;
    }

    /// <summary>异步从当前虚拟位置读取字节；索引区间由内存提供，其余映射到底层文件。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || Position >= Length) return 0;
        if (Position >= indexOffset && Position < indexOffset + index.Length)
        {
            // 当前请求落在虚拟 sidx 区间：直接从内存复制，并限制在索引长度内。
            var count = (int)Math.Min(buffer.Length, indexOffset + index.Length - Position);
            index.AsMemory((int)(Position - indexOffset), count).CopyTo(buffer);
            Position += count;
            // 返回本次从索引复制的字节数。
            return count;
        }
        // 虚拟位置越过索引后需减去索引长度，再映射到底层文件偏移。
        file.Position = Position < indexOffset ? Position : Position - index.Length;
        // 遇到索引起点前最多读到索引插入位置，避免越过索引区间。
        var limit = Position < indexOffset ? Math.Min(buffer.Length, indexOffset - Position) : buffer.Length;
        var read = await file.ReadAsync(buffer[..(int)limit], cancellationToken);
        Position += read;
        // 更新虚拟位置并返回本次实际读取字节数。
        return read;
    }

    /// <summary>按指定起点计算并设置虚拟流位置。</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        // 返回更新后的虚拟位置。
        return Position;
    }

    /// <summary>释放底层录像文件流。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) file.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>异步释放底层录像文件流并抑制终结器。</summary>
    public override async ValueTask DisposeAsync()
    {
        await file.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>只读流不支持刷新，调用将抛出 <see cref="NotSupportedException"/>。</summary>
    public override void Flush() => throw new NotSupportedException();
    /// <summary>只读流不支持修改长度，调用将抛出 <see cref="NotSupportedException"/>。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <summary>只读流不支持写入，调用将抛出 <see cref="NotSupportedException"/>。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
