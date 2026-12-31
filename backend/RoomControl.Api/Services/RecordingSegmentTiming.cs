using System.Globalization;
using System.Text.RegularExpressions;

namespace RoomControl.Api.Services;

/// <summary>从录像文件名时间戳与 MP4 元数据推导片段起止时间。</summary>
/// <remarks>文件名中的时间按站点本地时间解释；DST 跳过或重复的歧义时刻会被拒绝。</remarks>
internal static partial class RecordingSegmentTiming
{
    /// <summary>匹配文件名末尾的本地时间戳（精确到微秒），允许重复的 .mp4 后缀。</summary>
    [GeneratedRegex(@"(?:^|_)(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}-\d{6})(?:\.mp4)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimestampPattern();

    /// <summary>从文件名解析本地开始时间并转换为 UTC；无法解析或处于 DST 异常时刻时返回 null。</summary>
    /// <param name="fileName">录像文件名或完整路径。</param>
    /// <param name="timeZone">站点时区，用于解释文件名中的本地时间。</param>
    /// <returns>对应的 UTC 开始时间；无法确定时返回 null。</returns>
    public static DateTimeOffset? ReadStart(string fileName, TimeZoneInfo timeZone)
    {
        // 同时兼容 Windows 与 Unix 路径分隔符，只取文件名匹配末尾时间戳。
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        // 解析为未指定时区的本地时间，并拒绝夏令时不存在或重复的歧义时刻。
        var match = TimestampPattern().Match(name);
        if (!match.Success || !DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss-ffffff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            timeZone.IsInvalidTime(local) || timeZone.IsAmbiguousTime(local))
            return null;
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone));
    }

    /// <summary>读取 MP4 元数据中的总时长并叠加到开始时间，得到片段结束时间；读取失败时返回 null。</summary>
    /// <param name="path">录像文件完整路径；为空时返回 null。</param>
    /// <param name="start">片段开始时间。</param>
    /// <param name="logger">读取失败时记录告警的日志记录器。</param>
    /// <returns>片段结束时间；无法读取或叠加溢出时返回 null。</returns>
    public static DateTimeOffset? ReadEnd(
        string? path,
        DateTimeOffset start,
        ILogger logger)
    {
        if (path is null)
            return null;
        try
        {
            // 共享读取，允许 MediaMTX 仍在写入或滚动删除当前分片。
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var duration = Mp4Metadata.ReadDuration(file);
            // 拒绝缺失或会让结束时间超过 DateTimeOffset 上限的时长，避免叠加溢出。
            if (!duration.HasValue || duration.Value.Ticks > DateTimeOffset.MaxValue.UtcTicks - start.UtcTicks)
                return null;
            return start + duration.Value;
        }
        // 文件缺失、权限不足或元数据损坏时记录告警并降级为无结束时间。
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(exception, "无法读取录像片段时长：{FileName}", Path.GetFileName(path));
            return null;
        }
    }
}
