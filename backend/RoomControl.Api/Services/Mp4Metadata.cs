using System.Buffers.Binary;
using System.Text;

namespace RoomControl.Api.Services;

/// <summary>表示Mp4 Metadata相关的数据和职责。</summary>
internal static class Mp4Metadata
{
    /// <summary>编译时常量；初始化值为 4 * 1024 * 1024。</summary>
    internal const int MaxMetadataSize = 4 * 1024 * 1024;
    /// <summary>表示Box相关的数据和职责。</summary>
    internal readonly record struct Box(long Start, long Size, int HeaderSize, string Type)
    {
        /// <summary>获取或设置Content的当前值。</summary>
        public long Content => Start + HeaderSize;
        /// <summary>获取或设置End的当前值。</summary>
        public long End => Start + Size;
    }

    /// <summary>读取Duration并返回结果。</summary>
    public static TimeSpan? ReadDuration(FileStream file)
    {
        // offset：保存offset值。
        var offset = 0L;
        while (offset < file.Length)
        {
            // box：保存box值。
            var box = ReadBox(file, offset, file.Length);
            if (box.Type == "moov")
            {
                if (box.Size > MaxMetadataSize)
                    throw new InvalidDataException("录像元数据大小无效。");
                // header：保存header值。
                var header = ReadPayload(file, SingleChild(file, box, "mvhd"), 20);
                var (scaleOffset, durationOffset, version) = header[0] switch
                {
                    0 => (12, 16, 0),
                    1 => (20, 24, 1),
                    _ => throw new InvalidDataException("不支持的录像时间版本。")
                };
                // scale：保存scale值。
                var scale = Read32(header, scaleOffset);
                // duration：保存duration值。
                var duration = version == 0
                    ? Read32(header, durationOffset)
                    : header.Length >= 32
                        ? BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(durationOffset, 8))
                        : throw new InvalidDataException("录像时长信息不完整。");
                if (scale == 0 || duration == 0 ||
                    (version == 0 && duration == uint.MaxValue) || duration == ulong.MaxValue)
                    return null;
                // ticks：保存ticks值。
                var ticks = (decimal)duration * TimeSpan.TicksPerSecond / scale;
                return ticks > TimeSpan.MaxValue.Ticks ? null : TimeSpan.FromTicks((long)ticks);
            }
            offset = box.End;
        }
        return null;
    }

    /// <summary>执行Single Child的具体处理。</summary>
    public static Box SingleChild(FileStream file, Box parent, string type)
    {
        // found：保存found值。
        Box? found = null;
        // box：当前循环迭代出的元素。
        foreach (var box in Children(file, parent).Where(box => box.Type == type))
        {
            if (found.HasValue)
                throw new InvalidDataException($"录像包含多个 {type} 结构。");
            found = box;
        }
        return found ?? throw new InvalidDataException($"录像缺少 {type} 结构。");
    }

    /// <summary>执行Children的具体处理。</summary>
    public static IEnumerable<Box> Children(FileStream file, Box parent)
    {
        // offset：保存offset值。
        var offset = parent.Content;
        while (offset < parent.End)
        {
            // box：保存box值。
            var box = ReadBox(file, offset, parent.End);
            yield return box;
            offset = box.End;
        }
    }

    /// <summary>读取Box并返回结果。</summary>
    public static Box ReadBox(FileStream file, long offset, long end)
    {
        if (offset > end - 8)
            throw new InvalidDataException("录像结构不完整。");
        // header：保存header值。
        Span<byte> header = stackalloc byte[16];
        file.Position = offset;
        file.ReadExactly(header[..8]);
        // size：保存size值。
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        // type：保存type值。
        var type = Encoding.ASCII.GetString(header.Slice(4, 4));
        // headerSize：保存header Size值。
        var headerSize = 8;
        // actualSize：保存actual Size值。
        ulong actualSize = size;
        if (size == 1)
        {
            if (offset > end - 16)
                throw new InvalidDataException("录像结构不完整。");
            file.ReadExactly(header[8..16]);
            actualSize = BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
            headerSize = 16;
        }
        else if (size == 0)
            actualSize = (ulong)(end - offset);
        if (actualSize < (ulong)headerSize || actualSize > (ulong)(end - offset))
            throw new InvalidDataException("录像结构大小无效。");
        return new Box(offset, (long)actualSize, headerSize, type);
    }

    /// <summary>读取Payload并返回结果。</summary>
    public static byte[] ReadPayload(FileStream file, Box box, int minimum)
    {
        // size：保存size值。
        var size = box.Size - box.HeaderSize;
        if (size < minimum || size > MaxMetadataSize)
            throw new InvalidDataException("录像元数据大小无效。");
        // bytes：新创建的 二进制数据缓冲区。
        var bytes = new byte[(int)size];
        file.Position = box.Content;
        file.ReadExactly(bytes);
        // bytes：二进制数据缓冲区。
        return bytes;
    }

    /// <summary>读取32并返回结果。</summary>
    public static uint Read32(byte[] bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - 4)
            throw new InvalidDataException("录像元数据不完整。");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    }
}
