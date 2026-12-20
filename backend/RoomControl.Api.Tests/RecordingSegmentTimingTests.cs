using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class RecordingSegmentTimingTests
{
    [Fact]
    public void ReadStart_UsesFilenameTimeAndRecordingHostTimezone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test-utc-plus-8", TimeSpan.FromHours(8), "test", "test");
        var expected = new DateTimeOffset(2026, 12, 20, 1, 13, 52, TimeSpan.Zero).AddTicks(1_762_100);
        Assert.Equal(expected, RecordingSegmentTiming.ReadStart(
            @"room\楼栋_1楼_教室_2026-12-20_09-13-52-176210.mp4", zone));
        Assert.Equal(expected, RecordingSegmentTiming.ReadStart(
            "2026-12-20_09-13-52-176210.mp4.mp4", zone));
        Assert.Null(RecordingSegmentTiming.ReadStart("room_2026-02-31_09-13-52-176210.mp4", zone));
        Assert.Null(RecordingSegmentTiming.ReadStart("unexpected.mp4", zone));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ReadEnd_UsesMp4MovieDuration(int version)
    {
        var path = Path.GetTempFileName();
        try
        {
            var header = new byte[version == 0 ? 20 : 32];
            header[0] = (byte)version;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(version == 0 ? 12 : 20), 1000);
            if (version == 0)
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), 3_602_250);
            else
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(24), 3_602_250);
            var mvhd = Box("mvhd", header);
            File.WriteAllBytes(path, [.. Box("ftyp", [0, 0, 0, 0]), .. Box("mdat", [1, 2]), .. Box("moov", mvhd)]);
            var start = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
            Assert.Equal(start.AddSeconds(3602.25), RecordingSegmentTiming.ReadEnd(path, start, NullLogger.Instance));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadEnd_DoesNotInventTimeForMissingOrInvalidVideo()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            Assert.Null(RecordingSegmentTiming.ReadEnd(path, DateTimeOffset.UtcNow, NullLogger.Instance));
            Assert.Null(RecordingSegmentTiming.ReadEnd(null, DateTimeOffset.UtcNow, NullLogger.Instance));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Box(string type, byte[] payload)
    {
        var bytes = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        Encoding.ASCII.GetBytes(type, bytes.AsSpan(4, 4));
        payload.CopyTo(bytes, 8);
        return bytes;
    }
}
