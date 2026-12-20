using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class RecordingPreviewTests
{
    [Fact]
    public async Task IndexedPreview_ContainsSeekableIndexWithoutModifyingRecording()
    {
        var (original, offset, firstSize, secondSize) = Recording();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, original);
            using var service = new RecordingPreviewService(NullLogger<RecordingPreviewService>.Instance);
            await using var preview = await service.OpenAsync(path, CancellationToken.None);
            var actual = new byte[preview.Length];
            await preview.ReadExactlyAsync(actual);

            using var source = File.OpenRead(path);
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

            foreach (var position in new[] { offset - 2, offset + index.Bytes.Length - 2, actual.Length - 4 })
            {
                preview.Seek(position, SeekOrigin.Begin);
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

    [Fact]
    public async Task UnsupportedRecording_IsServedUnchanged()
    {
        var path = Path.GetTempFileName();
        var original = Box("ftyp", new byte[8]);
        try
        {
            await File.WriteAllBytesAsync(path, original);
            using var service = new RecordingPreviewService(NullLogger<RecordingPreviewService>.Instance);
            await using var preview = await service.OpenAsync(path, CancellationToken.None);
            var actual = new byte[preview.Length];
            await preview.ReadExactlyAsync(actual);
            Assert.Equal(original, actual);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReplacedRecording_InvalidatesCachedIndexAndFallsBack()
    {
        var (original, _, _, _) = Recording();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, original);
            using var service = new RecordingPreviewService(NullLogger<RecordingPreviewService>.Instance);
            await using (var indexed = await service.OpenAsync(path, CancellationToken.None))
                Assert.True(indexed.Length > original.Length);

            var changed = original.ToArray();
            var stco = changed.AsSpan().IndexOf("stco"u8);
            Assert.True(stco >= 0);
            Write32(changed, stco + 8, 1);
            await File.WriteAllBytesAsync(path, changed);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

            await using var preview = await service.OpenAsync(path, CancellationToken.None);
            var actual = new byte[preview.Length];
            await preview.ReadExactlyAsync(actual);
            Assert.Equal(changed, actual);
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static (byte[] File, int Offset, int FirstSize, int SecondSize) Recording()
    {
        var tkhd = new byte[24];
        Write32(tkhd, 12, 1);
        var mdhd = new byte[24];
        Write32(mdhd, 12, 1000);
        var hdlr = new byte[12];
        Encoding.ASCII.GetBytes("vide", hdlr.AsSpan(8, 4));
        var mvhd = new byte[20];
        Write32(mvhd, 12, 1000);
        Write32(mvhd, 16, 200);
        var moov = Box("moov", Box("mvhd", mvhd), Box("trak", Box("tkhd", tkhd),
            Box("mdia", Box("mdhd", mdhd), Box("hdlr", hdlr),
                Box("minf", Box("stbl", Box("stco", new byte[8]))))), Box("mvex"));
        var ftyp = Box("ftyp", new byte[8]);
        var first = Fragment(0, true);
        var second = Fragment(100, false);
        return ([.. ftyp, .. moov, .. first, .. second], ftyp.Length + moov.Length, first.Length, second.Length);
    }

    private static byte[] Fragment(ulong time, bool keyframe)
    {
        var tfhd = new byte[8];
        Write32(tfhd, 0, 0x00020000);
        Write32(tfhd, 4, 1);
        var tfdt = new byte[12];
        tfdt[0] = 1;
        BinaryPrimitives.WriteUInt64BigEndian(tfdt.AsSpan(4), time);
        var trun = new byte[24];
        Write32(trun, 0, 0x01000701);
        Write32(trun, 4, 1);
        Write32(trun, 12, 100);
        Write32(trun, 16, 4);
        Write32(trun, 20, keyframe ? 0u : 0x10000u);
        return [.. Box("moof", Box("traf", Box("tfhd", tfhd), Box("tfdt", tfdt), Box("trun", trun))),
            .. Box("mdat", [1, 2, 3, 4])];
    }

    private static byte[] Box(string type, params byte[][] contents)
    {
        var data = new byte[8 + contents.Sum(content => content.Length)];
        Write32(data, 0, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, data.AsSpan(4, 4));
        var offset = 8;
        foreach (var content in contents)
        {
            content.CopyTo(data, offset);
            offset += content.Length;
        }
        return data;
    }

    private static uint Read32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    private static void Write32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset, 4), value);
}
