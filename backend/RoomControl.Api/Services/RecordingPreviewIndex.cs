using System.Buffers.Binary;
using System.Text;
using static RoomControl.Api.Services.Mp4Metadata;

namespace RoomControl.Api.Services;

/// <summary>为受支持的 MediaMTX 分片 MP4 生成虚拟 sidx，不修改原录像。</summary>
internal static class RecordingPreviewIndex
{
    /// <summary>表示Index相关的数据和职责。</summary>
    /// <summary>执行Index的具体处理。</summary>
    internal sealed record Index(long Offset, byte[] Bytes);
    /// <summary>表示Fragment相关的数据和职责。</summary>
    private readonly record struct Fragment(long Offset, ulong Time, uint Duration, bool Keyframe);

    /// <summary>创建Create。</summary>
    public static Index Create(FileStream file, CancellationToken cancellationToken)
    {
        // length：保存length值。
        var length = file.Length;
        // ftyp：保存ftyp值。
        var ftyp = ReadBox(file, 0, length);
        // moov：保存moov值。
        var moov = ReadBox(file, ftyp.End, length);
        if (ftyp.Type != "ftyp" || moov.Type != "moov" || moov.Size > MaxMetadataSize)
            throw new InvalidDataException("录像不是支持的分片 MP4 格式。");

        var (trackId, timescale) = ReadVideoTrack(file, moov);
        // fragments：保存fragments值。
        var fragments = new List<Fragment>();
        // offset：保存offset值。
        var offset = moov.End;
        while (offset < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // moof：保存moof值。
            var moof = ReadBox(file, offset, length);
            if (moof.Type != "moof" || moof.Size > MaxMetadataSize)
                throw new InvalidDataException("录像包含不支持的顶层片段。");
            // mdat：保存mdat值。
            var mdat = ReadBox(file, moof.End, length);
            if (mdat.Type != "mdat" || mdat.End - moof.Start > 0x7fffffff)
                throw new InvalidDataException("录像包含不支持的媒体片段。");
            // fragment：保存fragment值。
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

        // bytes：新创建的 二进制数据缓冲区。
        var bytes = new byte[40 + fragments.Count * 12];
        Write32(bytes, 0, (uint)bytes.Length);
        Encoding.ASCII.GetBytes("sidx", bytes.AsSpan(4, 4));
        bytes[8] = 1;
        Write32(bytes, 12, trackId);
        Write32(bytes, 16, timescale);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(20, 8), fragments[0].Time);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(38, 2), (ushort)fragments.Count);

        // i：循环使用的局部状态或迭代变量。
        for (var i = 0; i < fragments.Count; i++)
        {
            // fragment：保存fragment值。
            var fragment = fragments[i];
            // nextOffset：保存next Offset值。
            var nextOffset = i + 1 < fragments.Count ? fragments[i + 1].Offset : length;
            // duration：保存duration值。
            var duration = i + 1 < fragments.Count
                ? fragments[i + 1].Time - fragment.Time
                : fragment.Duration;
            if (duration == 0 || duration > uint.MaxValue)
                throw new InvalidDataException("录像片段时长超出索引限制。");
            // entry：集合或映射中的单个条目。
            var entry = 40 + i * 12;
            Write32(bytes, entry, checked((uint)(nextOffset - fragment.Offset)));
            Write32(bytes, entry + 4, (uint)duration);
            Write32(bytes, entry + 8, fragment.Keyframe ? 0x90000000u : 0u);
        }
        return new Index(moov.End, bytes);
    }

    /// <summary>执行static的具体处理。</summary>
    private static (uint TrackId, uint Timescale) ReadVideoTrack(FileStream file, Box moov)
    {
        _ = SingleChild(file, moov, "mvex");
        (uint TrackId, uint Timescale)? video = null;
        // trak：当前循环迭代出的元素。
        foreach (var trak in Children(file, moov).Where(box => box.Type == "trak"))
        {
            if (Children(file, trak).Any(box => box.Type == "edts"))
                throw new InvalidDataException("录像使用不支持的编辑时间轴。");
            // tkhd：保存tkhd值。
            var tkhd = SingleChild(file, trak, "tkhd");
            // mdia：保存mdia值。
            var mdia = SingleChild(file, trak, "mdia");
            // stbl：保存stbl值。
            var stbl = SingleChild(file, SingleChild(file, mdia, "minf"), "stbl");
            // chunkOffsets：保存chunk Offsets值。
            var chunkOffsets = Children(file, stbl)
                .Where(box => box.Type is "stco" or "co64").ToArray();
            if (chunkOffsets.Length != 1 || Read32(ReadPayload(file, chunkOffsets[0], 8), 4) != 0)
                throw new InvalidDataException("录像包含无法安全移动的媒体偏移。");
            // hdlr：保存hdlr值。
            var hdlr = SingleChild(file, mdia, "hdlr");
            // handler：处理当前请求或事件的委托。
            var handler = ReadPayload(file, hdlr, 12);
            if (!handler.AsSpan(8, 4).SequenceEqual("vide"u8))
                continue;
            if (video.HasValue)
                throw new InvalidDataException("录像包含多个视频轨道。");
            // track：保存track值。
            var track = ReadPayload(file, tkhd, 24);
            // mdhd：保存mdhd值。
            var mdhd = ReadPayload(file, SingleChild(file, mdia, "mdhd"), 24);
            // trackOffset：保存track Offset值。
            var trackOffset = track[0] switch { 0 => 12, 1 => 20, _ => throw new InvalidDataException("不支持的轨道版本。") };
            // timeOffset：保存time Offset值。
            var timeOffset = mdhd[0] switch { 0 => 12, 1 => 20, _ => throw new InvalidDataException("不支持的时间轴版本。") };
            // id：保存id值。
            var id = Read32(track, trackOffset);
            // scale：保存scale值。
            var scale = Read32(mdhd, timeOffset);
            if (id == 0 || scale == 0)
                throw new InvalidDataException("录像轨道信息无效。");
            video = (id, scale);
        }
        return video ?? throw new InvalidDataException("录像缺少视频轨道。");
    }

    /// <summary>读取Fragment并返回结果。</summary>
    private static Fragment ReadFragment(FileStream file, Box moof, uint trackId)
    {
        // result：本次操作产生的结果。
        Fragment? result = null;
        // children：保存children值。
        var children = Children(file, moof).ToArray();
        if (children.Any(box => box.Type is not ("mfhd" or "traf")))
            throw new InvalidDataException("录像包含不支持的片段结构。");
        // traf：当前循环迭代出的元素。
        foreach (var traf in children.Where(box => box.Type == "traf"))
        {
            if (Children(file, traf).Any(box => box.Type is not ("tfhd" or "tfdt" or "trun")))
                throw new InvalidDataException("录像包含不支持的轨道结构。");
            // tfhd：保存tfhd值。
            var tfhd = ReadPayload(file, SingleChild(file, traf, "tfhd"), 8);
            if (Read32(tfhd, 0) != 0x00020000)
                throw new InvalidDataException("录像使用不支持的媒体偏移。");
            if (Read32(tfhd, 4) != trackId)
                continue;
            if (result.HasValue)
                throw new InvalidDataException("录像使用不支持的视频片段布局。");

            // tfdt：保存tfdt值。
            var tfdt = ReadPayload(file, SingleChild(file, traf, "tfdt"), 8);
            if ((Read32(tfdt, 0) & 0x00ffffff) != 0)
                throw new InvalidDataException("录像使用不支持的时间戳标志。");
            // time：保存time值。
            var time = tfdt[0] switch
            {
                0 => Read32(tfdt, 4),
                1 when tfdt.Length >= 12 => BinaryPrimitives.ReadUInt64BigEndian(tfdt.AsSpan(4, 8)),
                _ => throw new InvalidDataException("不支持的片段时间戳版本。")
            };
            // trun：保存trun值。
            var trun = ReadPayload(file, SingleChild(file, traf, "trun"), 12);
            if (trun[0] > 1 || (Read32(trun, 0) & 0x00ffffff) != 0x00000701)
                throw new InvalidDataException("录像使用不支持的视频采样布局。");
            // count：本次计算得到的数量。
            var count = Read32(trun, 4);
            if (count == 0 || count > (trun.Length - 12) / 12)
                throw new InvalidDataException("录像视频采样数据无效。");
            // duration：保存duration值。
            ulong duration = 0;
            // i：循环使用的局部状态或迭代变量。
            for (var i = 0; i < count; i++)
                duration += Read32(trun, checked(12 + (int)i * 12));
            if (duration == 0 || duration > uint.MaxValue)
                throw new InvalidDataException("录像视频采样时长无效。");
            // flags：保存flags值。
            var flags = Read32(trun, 20);
            result = new Fragment(moof.Start, time, (uint)duration, (flags & 0x10000) == 0);
        }
        return result ?? throw new InvalidDataException("录像片段缺少视频轨道。");
    }

    /// <summary>将32写入目标。</summary>
    private static void Write32(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);
}
