using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Models;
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

    [Fact]
    public void SegmentDiagnostics_ReportsGapsWithoutInventingMissingTimes()
    {
        var logger = new CaptureLogger<CameraRecordingService>();
        var recording = new CameraRecording();
        CameraRecordingSegment Segment(string time, double? duration)
        {
            var name = $"room_2026-12-20_15-58-{time}-000000.mp4";
            var start = RecordingSegmentTiming.ReadStart(name, TimeZoneInfo.Local)!.Value;
            return new CameraRecordingSegment
            {
                FileName = name,
                StartedAtUtc = start,
                EndedAtUtc = duration.HasValue ? start.AddSeconds(duration.Value) : null
            };
        }

        var first = Segment("00", 10);
        var second = Segment("15", 10);
        var third = Segment("25", null);
        var fourth = Segment("50", 2);
        CameraRecordingService.LogSegmentDiagnostics(logger, recording, [fourth, second, first, third]);

        var gap = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("Possible camera recording gap", gap.Message);
        Assert.Equal(5d, gap.Properties["GapSeconds"]);
        Assert.Equal(first.FileName, gap.Properties["PreviousFileName"]);
        Assert.Equal(second.FileName, gap.Properties["NextFileName"]);
        Assert.Equal(4, logger.Entries.Count(entry => entry.Level == LogLevel.Information));
    }

    [Fact]
    public void SegmentDiagnostics_DoesNotReportGapCoveredByOverlappingSegment()
    {
        var logger = new CaptureLogger<CameraRecordingService>();
        var names = new[] { "00", "05", "10" };
        var segments = names.Select((seconds, index) =>
        {
            var name = $"room_2026-12-20_15-58-{seconds}-000000.mp4";
            var start = RecordingSegmentTiming.ReadStart(name, TimeZoneInfo.Local)!.Value;
            return new CameraRecordingSegment
            {
                FileName = name,
                StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(index == 0 ? 20 : 1)
            };
        }).ToArray();

        CameraRecordingService.LogSegmentDiagnostics(logger, new CameraRecording(), segments);

        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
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

internal sealed class CaptureLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Dictionary<string, object?> Properties)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var properties = state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.ToDictionary(value => value.Key, value => value.Value)
            : [];
        Entries.Add((logLevel, formatter(state, exception), properties));
    }
}
