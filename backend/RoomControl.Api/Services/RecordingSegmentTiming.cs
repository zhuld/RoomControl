using System.Globalization;
using System.Text.RegularExpressions;

namespace RoomControl.Api.Services;

internal static partial class RecordingSegmentTiming
{
    [GeneratedRegex(@"(?:^|_)(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}-\d{6})(?:\.mp4)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimestampPattern();

    public static DateTimeOffset? ReadStart(string fileName, TimeZoneInfo timeZone)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var match = TimestampPattern().Match(name);
        if (!match.Success || !DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss-ffffff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            timeZone.IsInvalidTime(local) || timeZone.IsAmbiguousTime(local))
            return null;
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone));
    }

    public static DateTimeOffset? ReadEnd(
        string? path,
        DateTimeOffset start,
        ILogger logger)
    {
        if (path is null)
            return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var duration = Mp4Metadata.ReadDuration(file);
            if (!duration.HasValue || duration.Value.Ticks > DateTimeOffset.MaxValue.UtcTicks - start.UtcTicks)
                return null;
            return start + duration.Value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(exception, "无法读取录像片段时长：{FileName}", Path.GetFileName(path));
            return null;
        }
    }
}
