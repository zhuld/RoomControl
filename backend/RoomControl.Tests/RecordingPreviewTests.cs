using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证Recording Preview Tests相关行为及约束。</summary>
public sealed class RecordingPreviewTests
{
    /// <summary>执行Indexed Preview_Contains Seekable Index Without Modifying Recording的具体处理。</summary>
    [Fact]
    public async Task IndexedPreview_ContainsSeekableIndexWithoutModifyingRecording()
    {
        var (original, offset, firstSize, secondSize) = Recording();
        // path：文件或资源的完整路径。
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, original);
            // service：新创建的 本次调用的业务服务。
            using var service = new RecordingPreviewService(NullLogger<RecordingPreviewService>.Instance);
            // preview：保存preview值。
            await using var preview = await service.OpenAsync(path, CancellationToken.None);
            // actual：保存actual值。
            var actual = new byte[preview.Length];
            await preview.ReadExactlyAsync(actual);

            // source：保存source值。
            using var source = File.OpenRead(path);
            // index：集合或缓冲区中的位置。
            var index = RecordingPreviewIndex.Create(source, CancellationToken.None);
            Assert.Equal(offset, index.Offset);
            Assert.Equal(original[..offset], actual[..offset]);
            Assert.Equal(original[offset..], actual[(offset + index.Bytes.Length)..]);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal("sidx", Encoding.ASCII.GetString(index.Bytes, 4, 4));
            Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(index.Bytes.AsSpan(38)));
            Assert.Equal((uint)firstSize, Read32(index.Bytes, 40));
            Assert.Equal(100u, Read32(index.Bytes, 44));
            Assert.Equal(0x90000000u, Read32(index.Bytes, 48));
            Assert.Equal((uint)secondSize, Read32(index.Bytes, 52));
            Assert.Equal(100u, Read32(index.Bytes, 56));
            Assert.Equal(0u, Read32(index.Bytes, 60));

            // position：当前循环迭代出的元素。
            foreach (var position in new[] { offset - 2, offset + index.Bytes.Length - 2, actual.Length - 4 })
            {
                preview.Seek(position, SeekOrigin.Begin);
                // part：保存part值。
                var part = new byte[4];
                await preview.ReadExactlyAsync(part);
                Assert.Equal(actual[position..(position + 4)], part);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>执行Unsupported Recording_Is Served Unchanged的具体处理。</summary>
    [Fact]
    public async Task UnsupportedRecording_IsServedUnchanged()
    {
        // path：文件或资源的完整路径。
        var path = Path.GetTempFileName();
        // original：保存original值。
        var original = Box("ftyp", new byte[8]);
        try
        {
            await File.WriteAllBytesAsync(path, original);
            // service：新创建的 本次调用的业务服务。
            using var service = new RecordingPreviewService(NullLogger<RecordingPreviewService>.Instance);
            // preview：保存preview值。
            await using var preview = await service.OpenAsync(path, CancellationToken.None);
            // actual：保存actual值。
            var actual = new byte[preview.Length];
            await preview.ReadExactlyAsync(actual);
            Assert.Equal(original, actual);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>执行Replaced Recording_Invalidates Cached Index And Falls Back的具体处理。</summary>
    [Fact]
    public async Task ReplacedRecording_InvalidatesCachedIndexAndFallsBack()
    {
        var (original, _, _, _) = Recording();
        // path：文件或资源的完整路径。
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, original);
            // service：新创建的 本次调用的业务服务。
            using var service = new RecordingPreviewService(NullLogger<RecordingPreviewService>.Instance);
            await using (var indexed = await service.OpenAsync(path, CancellationToken.None))
                Assert.True(indexed.Length > original.Length);

            // changed：保存changed值。
            var changed = original.ToArray();
            // stco：保存stco值。
            var stco = changed.AsSpan().IndexOf("stco"u8);
            Assert.True(stco >= 0);
            Write32(changed, stco + 8, 1);
            await File.WriteAllBytesAsync(path, changed);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

            // preview：保存preview值。
            await using var preview = await service.OpenAsync(path, CancellationToken.None);
            // actual：保存actual值。
            var actual = new byte[preview.Length];
            await preview.ReadExactlyAsync(actual);
            Assert.Equal(changed, actual);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>执行static的具体处理。</summary>
    internal static (byte[] File, int Offset, int FirstSize, int SecondSize) Recording()
    {
        // tkhd：保存tkhd值。
        var tkhd = new byte[24];
        Write32(tkhd, 12, 1);
        // mdhd：保存mdhd值。
        var mdhd = new byte[24];
        Write32(mdhd, 12, 1000);
        // hdlr：保存hdlr值。
        var hdlr = new byte[12];
        Encoding.ASCII.GetBytes("vide", hdlr.AsSpan(8, 4));
        // mvhd：保存mvhd值。
        var mvhd = new byte[20];
        Write32(mvhd, 12, 1000);
        Write32(mvhd, 16, 200);
        // moov：保存moov值。
        var moov = Box("moov", Box("mvhd", mvhd), Box("trak", Box("tkhd", tkhd),
            Box("mdia", Box("mdhd", mdhd), Box("hdlr", hdlr),
                Box("minf", Box("stbl", Box("stco", new byte[8]))))), Box("mvex"));
        // ftyp：保存ftyp值。
        var ftyp = Box("ftyp", new byte[8]);
        // first：保存first值。
        var first = Fragment(0, true);
        // second：保存second值。
        var second = Fragment(100, false);
        return ([.. ftyp, .. moov, .. first, .. second], ftyp.Length + moov.Length, first.Length, second.Length);
    }

    /// <summary>执行Fragment的具体处理。</summary>
    private static byte[] Fragment(ulong time, bool keyframe)
    {
        // tfhd：保存tfhd值。
        var tfhd = new byte[8];
        Write32(tfhd, 0, 0x00020000);
        Write32(tfhd, 4, 1);
        // tfdt：保存tfdt值。
        var tfdt = new byte[12];
        tfdt[0] = 1;
        BinaryPrimitives.WriteUInt64BigEndian(tfdt.AsSpan(4), time);
        // trun：保存trun值。
        var trun = new byte[24];
        Write32(trun, 0, 0x01000701);
        Write32(trun, 4, 1);
        Write32(trun, 12, 100);
        Write32(trun, 16, 4);
        Write32(trun, 20, keyframe ? 0u : 0x10000u);
        return [.. Box("moof", Box("traf", Box("tfhd", tfhd), Box("tfdt", tfdt), Box("trun", trun))),
            .. Box("mdat", [1, 2, 3, 4])];
    }

    /// <summary>执行Box的具体处理。</summary>
    private static byte[] Box(string type, params byte[][] contents)
    {
        // data：保存data值。
        var data = new byte[8 + contents.Sum(content => content.Length)];
        Write32(data, 0, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, data.AsSpan(4, 4));
        // offset：保存offset值。
        var offset = 8;
        // content：当前循环迭代出的元素。
        foreach (var content in contents)
        {
            content.CopyTo(data, offset);
            offset += content.Length;
        }
        // data：保存data值。
        return data;
    }

    /// <summary>读取32并返回结果。</summary>
    private static uint Read32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    /// <summary>将32写入目标。</summary>
    private static void Write32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset, 4), value);
}
