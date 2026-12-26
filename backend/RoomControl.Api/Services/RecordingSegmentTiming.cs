using System.Globalization;
using System.Text.RegularExpressions;

namespace RoomControl.Api.Services;

/// <summary>表示Recording Segment Timing相关的数据和职责。</summary>
internal static partial class RecordingSegmentTiming
{
    /// <summary>执行Timestamp Pattern的具体处理。</summary>
    [GeneratedRegex(@"(?:^|_)(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}-\d{6})(?:\.mp4)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimestampPattern();

    /// <summary>读取Start并返回结果。</summary>
    public static DateTimeOffset? ReadStart(string fileName, TimeZoneInfo timeZone)
    {
        // name：用于匹配或展示的名称。
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        // match：正则匹配或地址匹配结果。
        var match = TimestampPattern().Match(name);
        if (!match.Success || !DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss-ffffff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            timeZone.IsInvalidTime(local) || timeZone.IsAmbiguousTime(local))
            return null;
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone));
    }

    /// <summary>读取End并返回结果。</summary>
    public static DateTimeOffset? ReadEnd(
        string? path,
        DateTimeOffset start,
        ILogger logger)
    {
        if (path is null)
            return null;
        try
        {
            // file：新创建的 本次读取或写入的文件。
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            // duration：保存duration值。
            var duration = Mp4Metadata.ReadDuration(file);
            if (!duration.HasValue || duration.Value.Ticks > DateTimeOffset.MaxValue.UtcTicks - start.UtcTicks)
                return null;
            return start + duration.Value;
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(exception, "无法读取录像片段时长：{FileName}", Path.GetFileName(path));
            return null;
        }
    }
}
