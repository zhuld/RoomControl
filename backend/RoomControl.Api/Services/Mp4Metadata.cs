using System.Buffers.Binary;
using System.Text;

namespace RoomControl.Api.Services;

internal static class Mp4Metadata
{
    internal const int MaxMetadataSize = 4 * 1024 * 1024;
    internal readonly record struct Box(long Start, long Size, int HeaderSize, string Type)
    {
        public long Content => Start + HeaderSize;
        public long End => Start + Size;
    }

    public static TimeSpan? ReadDuration(FileStream file)
    {
        var offset = 0L;
        while (offset < file.Length)
        {
            var box = ReadBox(file, offset, file.Length);
            if (box.Type == "moov")
            {
                if (box.Size > MaxMetadataSize)
                    throw new InvalidDataException("录像元数据大小无效。");
                var header = ReadPayload(file, SingleChild(file, box, "mvhd"), 20);
                var (scaleOffset, durationOffset, version) = header[0] switch
                {
                    0 => (12, 16, 0),
                    1 => (20, 24, 1),
                    _ => throw new InvalidDataException("不支持的录像时间版本。")
                };
                var scale = Read32(header, scaleOffset);
                var duration = version == 0
                    ? Read32(header, durationOffset)
                    : header.Length >= 32
                        ? BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(durationOffset, 8))
                        : throw new InvalidDataException("录像时长信息不完整。");
                if (scale == 0 || duration == 0 ||
                    (version == 0 && duration == uint.MaxValue) || duration == ulong.MaxValue)
                    return null;
                var ticks = (decimal)duration * TimeSpan.TicksPerSecond / scale;
                return ticks > TimeSpan.MaxValue.Ticks ? null : TimeSpan.FromTicks((long)ticks);
            }
            offset = box.End;
        }
        return null;
    }

    public static Box SingleChild(FileStream file, Box parent, string type)
    {
        Box? found = null;
        foreach (var box in Children(file, parent).Where(box => box.Type == type))
        {
            if (found.HasValue)
                throw new InvalidDataException($"录像包含多个 {type} 结构。");
            found = box;
        }
        return found ?? throw new InvalidDataException($"录像缺少 {type} 结构。");
    }

    public static IEnumerable<Box> Children(FileStream file, Box parent)
    {
        var offset = parent.Content;
        while (offset < parent.End)
        {
            var box = ReadBox(file, offset, parent.End);
            yield return box;
            offset = box.End;
        }
    }

    public static Box ReadBox(FileStream file, long offset, long end)
    {
        if (offset > end - 8)
            throw new InvalidDataException("录像结构不完整。");
        Span<byte> header = stackalloc byte[16];
        file.Position = offset;
        file.ReadExactly(header[..8]);
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        var type = Encoding.ASCII.GetString(header.Slice(4, 4));
        var headerSize = 8;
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

    public static byte[] ReadPayload(FileStream file, Box box, int minimum)
    {
        var size = box.Size - box.HeaderSize;
        if (size < minimum || size > MaxMetadataSize)
            throw new InvalidDataException("录像元数据大小无效。");
        var bytes = new byte[(int)size];
        file.Position = box.Content;
        file.ReadExactly(bytes);
        return bytes;
    }

    public static uint Read32(byte[] bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - 4)
            throw new InvalidDataException("录像元数据不完整。");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    }
}
