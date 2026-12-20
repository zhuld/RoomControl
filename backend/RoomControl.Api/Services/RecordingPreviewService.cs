using Microsoft.Extensions.Caching.Memory;

namespace RoomControl.Api.Services;

public sealed class RecordingPreviewService(ILogger<RecordingPreviewService> logger) : IDisposable
{
    private sealed record CachedIndex(RecordingPreviewIndex.Index? Value);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 });
    private readonly SemaphoreSlim _indexGate = new(1, 1);

    public async Task<Stream> OpenAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            var length = file.Length;
            var modified = File.GetLastWriteTimeUtc(path);
            var key = (path, length, modified);
            if (!_cache.TryGetValue(key, out CachedIndex? cached))
            {
                await _indexGate.WaitAsync(cancellationToken);
                try
                {
                    if (!_cache.TryGetValue(key, out cached))
                    {
                        RecordingPreviewIndex.Index? index;
                        try
                        {
                            index = RecordingPreviewIndex.Create(file, cancellationToken);
                        }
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

    public void Dispose()
    {
        _cache.Dispose();
        _indexGate.Dispose();
    }
}

internal sealed class IndexedRecordingStream(FileStream file, long indexOffset, byte[] index) : Stream
{
    private long _position;
    public override bool CanRead => file.CanRead;
    public override bool CanSeek => file.CanSeek;
    public override bool CanWrite => false;
    public override long Length => checked(file.Length + index.Length);
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty || Position >= Length) return 0;
        if (Position >= indexOffset && Position < indexOffset + index.Length)
        {
            var count = (int)Math.Min(buffer.Length, indexOffset + index.Length - Position);
            index.AsSpan((int)(Position - indexOffset), count).CopyTo(buffer);
            Position += count;
            return count;
        }
        file.Position = Position < indexOffset ? Position : Position - index.Length;
        var limit = Position < indexOffset ? Math.Min(buffer.Length, indexOffset - Position) : buffer.Length;
        var read = file.Read(buffer[..(int)limit]);
        Position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || Position >= Length) return 0;
        if (Position >= indexOffset && Position < indexOffset + index.Length)
        {
            var count = (int)Math.Min(buffer.Length, indexOffset + index.Length - Position);
            index.AsMemory((int)(Position - indexOffset), count).CopyTo(buffer);
            Position += count;
            return count;
        }
        file.Position = Position < indexOffset ? Position : Position - index.Length;
        var limit = Position < indexOffset ? Math.Min(buffer.Length, indexOffset - Position) : buffer.Length;
        var read = await file.ReadAsync(buffer[..(int)limit], cancellationToken);
        Position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        return Position;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) file.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await file.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    public override void Flush() => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
