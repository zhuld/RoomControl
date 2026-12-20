using System.Buffers.Binary;
using System.Text;

namespace RoomControl.Api.Services;

/// <summary>为受支持的 MediaMTX 分片 MP4 生成虚拟 sidx，不修改原录像。</summary>
internal static class RecordingPreviewIndex
{
    internal sealed record Index(long Offset, byte[] Bytes);
    private readonly record struct Box(long Start, long Size, int HeaderSize, string Type)
    {
        public long Content => Start + HeaderSize;
        public long End => Start + Size;
    }

    private readonly record struct Fragment(long Offset, ulong Time, uint Duration, bool Keyframe);
    private const int MaxMetadataSize = 4 * 1024 * 1024;

    public static Index Create(FileStream file, CancellationToken cancellationToken)
    {
        var length = file.Length;
        var ftyp = ReadBox(file, 0, length);
        var moov = ReadBox(file, ftyp.End, length);
        if (ftyp.Type != "ftyp" || moov.Type != "moov" || moov.Size > MaxMetadataSize)
            throw new InvalidDataException("录像不是支持的分片 MP4 格式。");

        var (trackId, timescale) = ReadVideoTrack(file, moov);
        var fragments = new List<Fragment>();
        var offset = moov.End;
        while (offset < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moof = ReadBox(file, offset, length);
            if (moof.Type != "moof" || moof.Size > MaxMetadataSize)
                throw new InvalidDataException("录像包含不支持的顶层片段。");
            var mdat = ReadBox(file, moof.End, length);
            if (mdat.Type != "mdat" || mdat.End - moof.Start > 0x7fffffff)
                throw new InvalidDataException("录像包含不支持的媒体片段。");
            var fragment = ReadFragment(file, moof, trackId);
            if (fragments.Count > 0 && fragment.Time <= fragments[^1].Time)
                throw new InvalidDataException("录像片段时间戳不是递增的。");
            fragments.Add(fragment);
            if (fragments.Count > ushort.MaxValue)
                throw new InvalidDataException("录像片段数量超过索引限制。");
            offset = mdat.End;
        }
        if (fragments.Count == 0)
            throw new InvalidDataException("录像没有可索引的片段。");

        var bytes = new byte[40 + fragments.Count * 12];
        Write32(bytes, 0, (uint)bytes.Length);
        Encoding.ASCII.GetBytes("sidx", bytes.AsSpan(4, 4));
        bytes[8] = 1;
        Write32(bytes, 12, trackId);
        Write32(bytes, 16, timescale);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(20, 8), fragments[0].Time);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(38, 2), (ushort)fragments.Count);

        for (var i = 0; i < fragments.Count; i++)
        {
            var fragment = fragments[i];
            var nextOffset = i + 1 < fragments.Count ? fragments[i + 1].Offset : length;
            var duration = i + 1 < fragments.Count
                ? fragments[i + 1].Time - fragment.Time
                : fragment.Duration;
            if (duration == 0 || duration > uint.MaxValue)
                throw new InvalidDataException("录像片段时长超出索引限制。");
            var entry = 40 + i * 12;
            Write32(bytes, entry, checked((uint)(nextOffset - fragment.Offset)));
            Write32(bytes, entry + 4, (uint)duration);
            Write32(bytes, entry + 8, fragment.Keyframe ? 0x90000000u : 0u);
        }
        return new Index(moov.End, bytes);
    }

    private static (uint TrackId, uint Timescale) ReadVideoTrack(FileStream file, Box moov)
    {
        _ = SingleChild(file, moov, "mvex");
        (uint TrackId, uint Timescale)? video = null;
        foreach (var trak in Children(file, moov).Where(box => box.Type == "trak"))
        {
            if (Children(file, trak).Any(box => box.Type == "edts"))
                throw new InvalidDataException("录像使用不支持的编辑时间轴。");
            var tkhd = SingleChild(file, trak, "tkhd");
            var mdia = SingleChild(file, trak, "mdia");
            var stbl = SingleChild(file, SingleChild(file, mdia, "minf"), "stbl");
            var chunkOffsets = Children(file, stbl)
                .Where(box => box.Type is "stco" or "co64").ToArray();
            if (chunkOffsets.Length != 1 || Read32(ReadPayload(file, chunkOffsets[0], 8), 4) != 0)
                throw new InvalidDataException("录像包含无法安全移动的媒体偏移。");
            var hdlr = SingleChild(file, mdia, "hdlr");
            var handler = ReadPayload(file, hdlr, 12);
            if (!handler.AsSpan(8, 4).SequenceEqual("vide"u8))
                continue;
            if (video.HasValue)
                throw new InvalidDataException("录像包含多个视频轨道。");
            var track = ReadPayload(file, tkhd, 24);
            var mdhd = ReadPayload(file, SingleChild(file, mdia, "mdhd"), 24);
            var trackOffset = track[0] switch { 0 => 12, 1 => 20, _ => throw new InvalidDataException("不支持的轨道版本。") };
            var timeOffset = mdhd[0] switch { 0 => 12, 1 => 20, _ => throw new InvalidDataException("不支持的时间轴版本。") };
            var id = Read32(track, trackOffset);
            var scale = Read32(mdhd, timeOffset);
            if (id == 0 || scale == 0)
                throw new InvalidDataException("录像轨道信息无效。");
            video = (id, scale);
        }
        return video ?? throw new InvalidDataException("录像缺少视频轨道。");
    }

    private static Fragment ReadFragment(FileStream file, Box moof, uint trackId)
    {
        Fragment? result = null;
        var children = Children(file, moof).ToArray();
        if (children.Any(box => box.Type is not ("mfhd" or "traf")))
            throw new InvalidDataException("录像包含不支持的片段结构。");
        foreach (var traf in children.Where(box => box.Type == "traf"))
        {
            if (Children(file, traf).Any(box => box.Type is not ("tfhd" or "tfdt" or "trun")))
                throw new InvalidDataException("录像包含不支持的轨道结构。");
            var tfhd = ReadPayload(file, SingleChild(file, traf, "tfhd"), 8);
            if (Read32(tfhd, 0) != 0x00020000)
                throw new InvalidDataException("录像使用不支持的媒体偏移。");
            if (Read32(tfhd, 4) != trackId)
                continue;
            if (result.HasValue)
                throw new InvalidDataException("录像使用不支持的视频片段布局。");

            var tfdt = ReadPayload(file, SingleChild(file, traf, "tfdt"), 8);
            if ((Read32(tfdt, 0) & 0x00ffffff) != 0)
                throw new InvalidDataException("录像使用不支持的时间戳标志。");
            var time = tfdt[0] switch
            {
                0 => Read32(tfdt, 4),
                1 when tfdt.Length >= 12 => BinaryPrimitives.ReadUInt64BigEndian(tfdt.AsSpan(4, 8)),
                _ => throw new InvalidDataException("不支持的片段时间戳版本。")
            };
            var trun = ReadPayload(file, SingleChild(file, traf, "trun"), 12);
            if (trun[0] > 1 || (Read32(trun, 0) & 0x00ffffff) != 0x00000701)
                throw new InvalidDataException("录像使用不支持的视频采样布局。");
            var count = Read32(trun, 4);
            if (count == 0 || count > (trun.Length - 12) / 12)
                throw new InvalidDataException("录像视频采样数据无效。");
            ulong duration = 0;
            for (var i = 0; i < count; i++)
                duration += Read32(trun, checked(12 + (int)i * 12));
            if (duration == 0 || duration > uint.MaxValue)
                throw new InvalidDataException("录像视频采样时长无效。");
            var flags = Read32(trun, 20);
            result = new Fragment(moof.Start, time, (uint)duration, (flags & 0x10000) == 0);
        }
        return result ?? throw new InvalidDataException("录像片段缺少视频轨道。");
    }

    private static Box SingleChild(FileStream file, Box parent, string type)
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

    private static IEnumerable<Box> Children(FileStream file, Box parent)
    {
        var offset = parent.Content;
        while (offset < parent.End)
        {
            var box = ReadBox(file, offset, parent.End);
            yield return box;
            offset = box.End;
        }
    }

    private static Box ReadBox(FileStream file, long offset, long end)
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

    private static byte[] ReadPayload(FileStream file, Box box, int minimum)
    {
        var size = box.Size - box.HeaderSize;
        if (size < minimum || size > MaxMetadataSize)
            throw new InvalidDataException("录像元数据大小无效。");
        var bytes = new byte[(int)size];
        file.Position = box.Content;
        file.ReadExactly(bytes);
        return bytes;
    }

    private static uint Read32(byte[] bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - 4)
            throw new InvalidDataException("录像元数据不完整。");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    }

    private static void Write32(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);
}
