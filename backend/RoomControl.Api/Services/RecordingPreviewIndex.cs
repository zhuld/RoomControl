using System.Buffers.Binary;
using System.Text;
using static RoomControl.Api.Services.Mp4Metadata;

namespace RoomControl.Api.Services;

/// <summary>为受支持的 MediaMTX 分片 MP4 生成虚拟 sidx，不修改原录像。</summary>
/// <remarks>解析 ftyp/moov 与后续 moof+mdat 片段，按片段基准时间与关键帧标志构造 sidx；插入点为 moov 末尾。</remarks>
internal static class RecordingPreviewIndex
{
    /// <summary>生成的虚拟索引：插入位置（moov 末尾）与完整 sidx 字节。</summary>
    internal sealed record Index(long Offset, byte[] Bytes);
    /// <summary>解析出的单个 moof 片段：文件偏移、基准时间、时长与是否关键帧。</summary>
    private readonly record struct Fragment(long Offset, ulong Time, uint Duration, bool Keyframe);

    /// <summary>解析分片 MP4 并在内存中生成单轨 sidx 索引。</summary>
    /// <param name="file">可随机读取的录像文件流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>索引插入偏移与 sidx 字节。</returns>
    /// <exception cref="InvalidDataException">录像不是受支持的分片 MP4 布局时抛出。</exception>
    /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
    public static Index Create(FileStream file, CancellationToken cancellationToken)
    {
        // 以文件长度作为所有盒子读取的边界；录像可能仍在写入，按当前快照长度解析。
        var length = file.Length;
        // 依次读取开头的 ftyp 与 moov，后者提供视频轨道 ID 和 timescale。
        var ftyp = ReadBox(file, 0, length);
        var moov = ReadBox(file, ftyp.End, length);
        if (ftyp.Type != "ftyp" || moov.Type != "moov" || moov.Size > MaxMetadataSize)
            throw new InvalidDataException("录像不是支持的分片 MP4 格式。");

        var (trackId, timescale) = ReadVideoTrack(file, moov);
        // 收集所有片段元数据，用于计算每条索引引用的偏移与时长。
        var fragments = new List<Fragment>();
        // 从 moov 末尾开始顺序扫描顶层片段。
        var offset = moov.End;
        while (offset < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 每个片段必须由 moof 元数据紧接 mdat 媒体数据组成。
            var moof = ReadBox(file, offset, length);
            if (moof.Type != "moof" || moof.Size > MaxMetadataSize)
                throw new InvalidDataException("录像包含不支持的顶层片段。");
            // 校验 mdat 类型与大小，引用大小必须能放入 32 位 sidx 字段。
            var mdat = ReadBox(file, moof.End, length);
            if (mdat.Type != "mdat" || mdat.End - moof.Start > 0x7fffffff)
                throw new InvalidDataException("录像包含不支持的媒体片段。");
            // 解析当前 moof 中目标视频轨道的时间与关键帧信息。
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

        // sidx 固定头 40 字节，每条引用项 12 字节。
        var bytes = new byte[40 + fragments.Count * 12];
        Write32(bytes, 0, (uint)bytes.Length);
        Encoding.ASCII.GetBytes("sidx", bytes.AsSpan(4, 4));
        bytes[8] = 1;
        Write32(bytes, 12, trackId);
        Write32(bytes, 16, timescale);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(20, 8), fragments[0].Time);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(38, 2), (ushort)fragments.Count);

        // 逐片段写入引用大小、子段时长和关键帧标志。
        for (var i = 0; i < fragments.Count; i++)
        {
            var fragment = fragments[i];
            // 引用范围从当前 moof 起点到下一个 moof 起点（末尾到文件结尾）。
            var nextOffset = i + 1 < fragments.Count ? fragments[i + 1].Offset : length;
            // 相邻片段基准时间差更精确，最后一片回退到 trun 累计时长。
            var duration = i + 1 < fragments.Count
                ? fragments[i + 1].Time - fragment.Time
                : fragment.Duration;
            if (duration == 0 || duration > uint.MaxValue)
                throw new InvalidDataException("录像片段时长超出索引限制。");
            // 条目在 sidx 中的字节偏移。
            var entry = 40 + i * 12;
            Write32(bytes, entry, checked((uint)(nextOffset - fragment.Offset)));
            Write32(bytes, entry + 4, (uint)duration);
            Write32(bytes, entry + 8, fragment.Keyframe ? 0x90000000u : 0u);
        }
        return new Index(moov.End, bytes);
    }

    /// <summary>定位唯一视频轨道并返回其 track ID 与媒体时间刻度。</summary>
    /// <param name="file">录像文件流。</param>
    /// <param name="moov">已定位的 moov 盒子。</param>
    /// <returns>视频轨道的 track ID 与 timescale。</returns>
    /// <exception cref="InvalidDataException">缺少分片扩展、存在不支持的轨道或媒体偏移时抛出。</exception>
    private static (uint TrackId, uint Timescale) ReadVideoTrack(FileStream file, Box moov)
    {
        // 必须先有 mvex 声明分片扩展，否则不是受支持的分片 MP4。
        _ = SingleChild(file, moov, "mvex");
        (uint TrackId, uint Timescale)? video = null;
        // 遍历 trak，拒绝带编辑列表（edts）的轨道以便偏移计算保持线性。
        foreach (var trak in Children(file, moov).Where(box => box.Type == "trak"))
        {
            if (Children(file, trak).Any(box => box.Type == "edts"))
                throw new InvalidDataException("录像使用不支持的编辑时间轴。");
            // 读取轨道头 tkhd、媒体容器 mdia 与采样表 stbl。
            var tkhd = SingleChild(file, trak, "tkhd");
            var mdia = SingleChild(file, trak, "mdia");
            var stbl = SingleChild(file, SingleChild(file, mdia, "minf"), "stbl");
            // 仅允许单一 chunk 偏移且偏移基准为 0，保证可在原文件前插入 sidx。
            var chunkOffsets = Children(file, stbl)
                .Where(box => box.Type is "stco" or "co64").ToArray();
            if (chunkOffsets.Length != 1 || Read32(ReadPayload(file, chunkOffsets[0], 8), 4) != 0)
                throw new InvalidDataException("录像包含无法安全移动的媒体偏移。");
            // handler 类型为 vide 才是视频轨道，其他轨道跳过。
            var hdlr = SingleChild(file, mdia, "hdlr");
            var handler = ReadPayload(file, hdlr, 12);
            if (!handler.AsSpan(8, 4).SequenceEqual("vide"u8))
                continue;
            if (video.HasValue)
                throw new InvalidDataException("录像包含多个视频轨道。");
            // 根据 tkhd/mdhd 版本选择字段偏移，提取 track ID 与 timescale。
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

    /// <summary>解析单个 moof 中目标视频轨道的时间、时长与关键帧标记。</summary>
    /// <param name="file">录像文件流。</param>
    /// <param name="moof">当前片段元数据盒子。</param>
    /// <param name="trackId">目标视频轨道 ID。</param>
    /// <returns>片段元数据。</returns>
    /// <exception cref="InvalidDataException">片段结构或采样布局不受支持时抛出。</exception>
    private static Fragment ReadFragment(FileStream file, Box moof, uint trackId)
    {
        // 目标 moof 应只包含一个视频 traf。
        Fragment? result = null;
        // moof 顶层只允许 mfhd 与 traf。
        var children = Children(file, moof).ToArray();
        if (children.Any(box => box.Type is not ("mfhd" or "traf")))
            throw new InvalidDataException("录像包含不支持的片段结构。");
        foreach (var traf in children.Where(box => box.Type == "traf"))
        {
            // 每个 traf 只能包含 tfhd/tfdt/trun；其他结构不支持。
            if (Children(file, traf).Any(box => box.Type is not ("tfhd" or "tfdt" or "trun")))
                throw new InvalidDataException("录像包含不支持的轨道结构。");
            // tfhd 标志必须为 0x00020000，且引用当前视频轨道。
            var tfhd = ReadPayload(file, SingleChild(file, traf, "tfhd"), 8);
            if (Read32(tfhd, 0) != 0x00020000)
                throw new InvalidDataException("录像使用不支持的媒体偏移。");
            if (Read32(tfhd, 4) != trackId)
                continue;
            if (result.HasValue)
                throw new InvalidDataException("录像使用不支持的视频片段布局。");

            // tfdt 只接受 version 0/1 且无其他标志，读取解码时间基准。
            var tfdt = ReadPayload(file, SingleChild(file, traf, "tfdt"), 8);
            if ((Read32(tfdt, 0) & 0x00ffffff) != 0)
                throw new InvalidDataException("录像使用不支持的时间戳标志。");
            // 根据 tfdt 版本读取 32/64 位基准时间。
            var time = tfdt[0] switch
            {
                0 => Read32(tfdt, 4),
                1 when tfdt.Length >= 12 => BinaryPrimitives.ReadUInt64BigEndian(tfdt.AsSpan(4, 8)),
                _ => throw new InvalidDataException("不支持的片段时间戳版本。")
            };
            // trun 只支持 version 0/1 且固定采样布局标志 0x00000701。
            var trun = ReadPayload(file, SingleChild(file, traf, "trun"), 12);
            if (trun[0] > 1 || (Read32(trun, 0) & 0x00ffffff) != 0x00000701)
                throw new InvalidDataException("录像使用不支持的视频采样布局。");
            // 每个采样条目 12 字节，数量必须与负载长度匹配。
            var count = Read32(trun, 4);
            if (count == 0 || count > (trun.Length - 12) / 12)
                throw new InvalidDataException("录像视频采样数据无效。");
            // 累加所有采样时长，作为最后一片的子段时长。
            ulong duration = 0;
            for (var i = 0; i < count; i++)
                duration += Read32(trun, checked(12 + (int)i * 12));
            if (duration == 0 || duration > uint.MaxValue)
                throw new InvalidDataException("录像视频采样时长无效。");
            // 首采样标志位 0x10000 为 0 表示同步/关键帧。
            var flags = Read32(trun, 20);
            result = new Fragment(moof.Start, time, (uint)duration, (flags & 0x10000) == 0);
        }
        return result ?? throw new InvalidDataException("录像片段缺少视频轨道。");
    }

    /// <summary>按大端序写入 32 位无符号整数。</summary>
    private static void Write32(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);
}
