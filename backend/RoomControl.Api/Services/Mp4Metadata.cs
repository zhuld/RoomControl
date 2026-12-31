using System.Buffers.Binary;
using System.Text;

namespace RoomControl.Api.Services;

/// <summary>最小化的 MP4/ISO BMFF 元数据解析器，仅读取 moov/mvhd 计算录像时长，不加载媒体数据。</summary>
/// <remarks>所有 box 都按声明大小校验边界，用于防御截断或恶意超大元数据；结构非法时统一抛出 <see cref="InvalidDataException"/>。</remarks>
internal static class Mp4Metadata
{
    /// <summary>单个元数据盒（如 moov）允许的最大字节数（4 MiB），超过视为无效文件。</summary>
    internal const int MaxMetadataSize = 4 * 1024 * 1024;
    /// <summary>MP4 box 的位置与大小描述。</summary>
    /// <param name="Start">box 相对于文件开头的起始偏移。</param>
    /// <param name="Size">包含头部在内的总字节数。</param>
    /// <param name="HeaderSize">头部字节数（8 或 16）。</param>
    /// <param name="Type">4 字符 ASCII 类型码。</param>
    internal readonly record struct Box(long Start, long Size, int HeaderSize, string Type)
    {
        /// <summary>box 载荷（内容）起始偏移，等于 Start + HeaderSize。</summary>
        public long Content => Start + HeaderSize;
        /// <summary>box 结束偏移（不含），等于 Start + Size，也是下一个同级 box 的起始偏移。</summary>
        public long End => Start + Size;
    }

    /// <summary>遍历顶层 box 查找 moov 并解析 mvhd，计算录像时长。</summary>
    /// <param name="file">支持随机定位的 MP4 文件流。</param>
    /// <returns>录像时长；缺少 moov、时间刻度/时长为 0、为全 1 未知值或超出可表示范围时返回 null。</returns>
    /// <remarks>支持 mvhd version 0（32 位时长）与 version 1（64 位时长）；结构缺失、重复或损坏时抛出 <see cref="InvalidDataException"/>。</remarks>
    public static TimeSpan? ReadDuration(FileStream file)
    {
        // 从文件开头顺序遍历顶层 box，直到遇到 moov。
        var offset = 0L;
        while (offset < file.Length)
        {
            var box = ReadBox(file, offset, file.Length);
            if (box.Type == "moov")
            {
                // 只解析 moov，并限制其大小避免异常文件占用过多内存。
                if (box.Size > MaxMetadataSize)
                    throw new InvalidDataException("录像元数据大小无效。");
                // mvhd 头部包含 version/flags、时间刻度与时长字段。
                var header = ReadPayload(file, SingleChild(file, box, "mvhd"), 20);
                var (scaleOffset, durationOffset, version) = header[0] switch
                {
                    // version 0 使用 32 位字段：时间刻度偏移 12、时长偏移 16。
                    0 => (12, 16, 0),
                    // version 1 使用 64 位字段：时间刻度偏移 20、时长偏移 24。
                    1 => (20, 24, 1),
                    _ => throw new InvalidDataException("不支持的录像时间版本。")
                };
                var scale = Read32(header, scaleOffset);
                var duration = version == 0
                    ? Read32(header, durationOffset)
                    : header.Length >= 32
                        ? BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(durationOffset, 8))
                        : throw new InvalidDataException("录像时长信息不完整。");
                // 时间刻度或时长为 0，或为全 1 未知值时不计算时长。
                if (scale == 0 || duration == 0 ||
                    (version == 0 && duration == uint.MaxValue) || duration == ulong.MaxValue)
                    return null;
                // duration / scale 为秒数，乘 TicksPerSecond 得到 ticks；用 decimal 避免乘法溢出。
                var ticks = (decimal)duration * TimeSpan.TicksPerSecond / scale;
                // 超出 TimeSpan 可表示范围视为无效时长。
                return ticks > TimeSpan.MaxValue.Ticks ? null : TimeSpan.FromTicks((long)ticks);
            }
            offset = box.End;
        }
        return null;
    }

    /// <summary>在父 box 的直接子 box 中查找唯一指定类型的子 box。</summary>
    /// <param name="file">MP4 文件流。</param>
    /// <param name="parent">父 box。</param>
    /// <param name="type">要查找的子 box 类型码。</param>
    /// <returns>找到的子 box 描述。</returns>
    /// <remarks>缺少该类型或出现多个同类型子 box 时抛出 <see cref="InvalidDataException"/>。</remarks>
    public static Box SingleChild(FileStream file, Box parent, string type)
    {
        Box? found = null;
        foreach (var box in Children(file, parent).Where(box => box.Type == type))
        {
            // 同类型子 box 出现两次以上视为结构损坏。
            if (found.HasValue)
                throw new InvalidDataException($"录像包含多个 {type} 结构。");
            found = box;
        }
        return found ?? throw new InvalidDataException($"录像缺少 {type} 结构。");
    }

    /// <summary>按顺序枚举父 box 载荷范围内的直接子 box。</summary>
    /// <param name="file">MP4 文件流。</param>
    /// <param name="parent">父 box。</param>
    /// <returns>子 box 序列。</returns>
    /// <remarks>按每个子 box 的结束偏移向前推进；遇到不完整或越界结构抛出 <see cref="InvalidDataException"/>。</remarks>
    public static IEnumerable<Box> Children(FileStream file, Box parent)
    {
        // 从父 box 载荷起点开始顺序读取，直到父 box 结束偏移。
        var offset = parent.Content;
        while (offset < parent.End)
        {
            var box = ReadBox(file, offset, parent.End);
            yield return box;
            offset = box.End;
        }
    }

    /// <summary>从指定偏移读取单个 MP4 box 头并校验大小。</summary>
    /// <param name="file">MP4 文件流。</param>
    /// <param name="offset">box 起始偏移。</param>
    /// <param name="end">父容器允许的结束偏移（不含）。</param>
    /// <returns>解析出的 box 描述。</returns>
    /// <remarks>支持 32 位大小、size==1 的 64 位扩展大小以及 size==0 延伸到父范围末尾；头部不完整或大小越界抛 <see cref="InvalidDataException"/>。</remarks>
    public static Box ReadBox(FileStream file, long offset, long end)
    {
        // 至少需要 8 字节完整头部，不足视为截断。
        if (offset > end - 8)
            throw new InvalidDataException("录像结构不完整。");
        // 复用 16 字节栈缓冲区读取基础头与可选的 64 位大小字段。
        Span<byte> header = stackalloc byte[16];
        file.Position = offset;
        file.ReadExactly(header[..8]);
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        // 类型码为 4 个 ASCII 字符，如 ftyp、moov、mvhd。
        var type = Encoding.ASCII.GetString(header.Slice(4, 4));
        var headerSize = 8;
        // 统一转为无符号 64 位大小，避免超大值在后续计算中溢出为负数。
        ulong actualSize = size;
        if (size == 1)
        {
            // 64 位扩展大小需要额外 8 字节头部，总头长 16 字节。
            if (offset > end - 16)
                throw new InvalidDataException("录像结构不完整。");
            file.ReadExactly(header[8..16]);
            actualSize = BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
            headerSize = 16;
        }
        else if (size == 0)
            // 大小为 0 的 box 一直延伸到父容器末尾。
            actualSize = (ulong)(end - offset);
        // 大小必须至少容纳头部，且不能超出父范围。
        if (actualSize < (ulong)headerSize || actualSize > (ulong)(end - offset))
            throw new InvalidDataException("录像结构大小无效。");
        return new Box(offset, (long)actualSize, headerSize, type);
    }

    /// <summary>读取 box 载荷到字节数组。</summary>
    /// <param name="file">MP4 文件流。</param>
    /// <param name="box">目标 box。</param>
    /// <param name="minimum">允许的最小载荷长度。</param>
    /// <returns>载荷字节数组。</returns>
    /// <remarks>载荷长度小于 minimum 或超过 <see cref="MaxMetadataSize"/> 时抛出 <see cref="InvalidDataException"/>。</remarks>
    public static byte[] ReadPayload(FileStream file, Box box, int minimum)
    {
        // 载荷大小为总大小减头部大小，并限制上下限防止过小解析越界或过大分配内存。
        var size = box.Size - box.HeaderSize;
        if (size < minimum || size > MaxMetadataSize)
            throw new InvalidDataException("录像元数据大小无效。");
        var bytes = new byte[(int)size];
        file.Position = box.Content;
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>从字节数组指定偏移读取大端 32 位无符号整数。</summary>
    /// <param name="bytes">源字节数组。</param>
    /// <param name="offset">起始偏移。</param>
    /// <returns>读取到的 32 位无符号整数。</returns>
    /// <remarks>偏移越界时抛出 <see cref="InvalidDataException"/>。</remarks>
    public static uint Read32(byte[] bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - 4)
            throw new InvalidDataException("录像元数据不完整。");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    }
}
