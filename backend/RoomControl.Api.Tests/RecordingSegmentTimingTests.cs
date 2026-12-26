using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证Recording Segment Timing Tests相关行为及约束。</summary>
public sealed class RecordingSegmentTimingTests
{
    /// <summary>读取Start_Uses Filename Time And Recording Host Timezone并返回结果。</summary>
    [Fact]
    public void ReadStart_UsesFilenameTimeAndRecordingHostTimezone()
    {
        // zone：保存zone值。
        var zone = TimeZoneInfo.CreateCustomTimeZone("test-utc-plus-8", TimeSpan.FromHours(8), "test", "test");
        // expected：保存expected值。
        var expected = new DateTimeOffset(2026, 12, 20, 1, 13, 52, TimeSpan.Zero).AddTicks(1_762_100);
        Assert.Equal(expected, RecordingSegmentTiming.ReadStart(
            @"room\楼栋_1楼_教室_2026-12-20_09-13-52-176210.mp4", zone));
        Assert.Equal(expected, RecordingSegmentTiming.ReadStart(
            "2026-12-20_09-13-52-176210.mp4.mp4", zone));
        Assert.Null(RecordingSegmentTiming.ReadStart("room_2026-02-31_09-13-52-176210.mp4", zone));
        Assert.Null(RecordingSegmentTiming.ReadStart("unexpected.mp4", zone));
    }

    [Theory]
    /// <summary>读取End_Uses Mp4 Movie Duration并返回结果。</summary>
    [InlineData(0)]
    /// <summary>读取End_Uses Mp4 Movie Duration并返回结果。</summary>
    [InlineData(1)]
    public void ReadEnd_UsesMp4MovieDuration(int version)
    {
        // path：文件或资源的完整路径。
        var path = Path.GetTempFileName();
        try
        {
            // header：保存header值。
            var header = new byte[version == 0 ? 20 : 32];
            header[0] = (byte)version;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(version == 0 ? 12 : 20), 1000);
            if (version == 0)
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), 3_602_250);
            else
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(24), 3_602_250);
            // mvhd：保存mvhd值。
            var mvhd = Box("mvhd", header);
            File.WriteAllBytes(path, [.. Box("ftyp", [0, 0, 0, 0]), .. Box("mdat", [1, 2]), .. Box("moov", mvhd)]);
            // start：保存start值。
            var start = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
            Assert.Equal(start.AddSeconds(3602.25), RecordingSegmentTiming.ReadEnd(path, start, NullLogger.Instance));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>读取End_Does Not Invent Time For Missing Or Invalid Video并返回结果。</summary>
    [Fact]
    public void ReadEnd_DoesNotInventTimeForMissingOrInvalidVideo()
    {
        // path：文件或资源的完整路径。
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

    /// <summary>执行Segment Diagnostics_Reports Gaps Without Inventing Missing Times的具体处理。</summary>
    [Fact]
    public void SegmentDiagnostics_ReportsGapsWithoutInventingMissingTimes()
    {
        // logger：保存logger值。
        var logger = new CaptureLogger<CameraRecordingService>();
        // recording：新创建的 当前录像对象。
        var recording = new CameraRecording();
        CameraRecordingSegment Segment(string time, double? duration)
        {
            // name：用于匹配或展示的名称。
            var name = $"room_2026-12-20_15-58-{time}-000000.mp4";
            // start：保存start值。
            var start = RecordingSegmentTiming.ReadStart(name, TimeZoneInfo.Local)!.Value;
            return new CameraRecordingSegment
            {
                FileName = name,
                StartedAtUtc = start,
                EndedAtUtc = duration.HasValue ? start.AddSeconds(duration.Value) : null
            };
        }

        // first：保存first值。
        var first = Segment("00", 10);
        // second：保存second值。
        var second = Segment("15", 10);
        // third：保存third值。
        var third = Segment("25", null);
        // fourth：保存fourth值。
        var fourth = Segment("50", 2);
        CameraRecordingService.LogSegmentDiagnostics(logger, recording, [fourth, second, first, third]);

        // gap：保存gap值。
        var gap = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("Possible camera recording gap", gap.Message);
        Assert.Equal(5d, gap.Properties["GapSeconds"]);
        Assert.Equal(first.FileName, gap.Properties["PreviousFileName"]);
        Assert.Equal(second.FileName, gap.Properties["NextFileName"]);
        Assert.Equal(4, logger.Entries.Count(entry => entry.Level == LogLevel.Information));
    }

    /// <summary>执行Segment Diagnostics_Does Not Report Gap Covered By Overlapping Segment的具体处理。</summary>
    [Fact]
    public void SegmentDiagnostics_DoesNotReportGapCoveredByOverlappingSegment()
    {
        // logger：保存logger值。
        var logger = new CaptureLogger<CameraRecordingService>();
        // names：保存names值。
        var names = new[] { "00", "05", "10" };
        // segments：待处理或已查询的录像片段集合。
        var segments = names.Select((seconds, index) =>
        {
            // name：用于匹配或展示的名称。
            var name = $"room_2026-12-20_15-58-{seconds}-000000.mp4";
            // start：保存start值。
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

    /// <summary>执行Box的具体处理。</summary>
    private static byte[] Box(string type, byte[] payload)
    {
        // bytes：新创建的 二进制数据缓冲区。
        var bytes = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        Encoding.ASCII.GetBytes(type, bytes.AsSpan(4, 4));
        payload.CopyTo(bytes, 8);
        // bytes：二进制数据缓冲区。
        return bytes;
    }

}

/// <summary>表示Capture Logger相关的数据和职责。</summary>
internal sealed class CaptureLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Dictionary<string, object?> Properties)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    /// <summary>判断是否满足Is Enabled条件。</summary>
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        // properties：保存properties值。
        var properties = state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.ToDictionary(value => value.Key, value => value.Value)
            : [];
        Entries.Add((logLevel, formatter(state, exception), properties));
    }
}
