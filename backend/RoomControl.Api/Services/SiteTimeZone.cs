namespace RoomControl.Api.Services;

/// <summary>
/// 站点时区。任务时间在界面上按站点本地时间填写，存储与 Quartz 触发统一使用 UTC。
/// 未配置 <c>Site:TimeZoneId</c> 时沿用服务器本地时区，保持旧部署行为。
/// </summary>
public sealed class SiteTimeZone
{
    /// <summary>使用已解析的时区创建站点时区实例。</summary>
    /// <param name="timeZone">目标时区信息。</param>
    private SiteTimeZone(TimeZoneInfo timeZone)
    {
        TimeZone = timeZone;
        Id = timeZone.Id;
    }

    /// <summary>从配置 Site:TimeZoneId 读取站点时区；未配置时沿用服务器本地时区。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <exception cref="InvalidOperationException">配置了无法识别的时区 ID 时抛出。</exception>
    public SiteTimeZone(IConfiguration configuration)
    {
        // 未配置时保持旧部署行为，直接使用服务器本地时区。
        var configured = configuration["Site:TimeZoneId"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            TimeZone = TimeZoneInfo.Local;
            Id = TimeZoneInfo.Local.Id;
            return;
        }

        // 支持 IANA 与 Windows 时区 ID；无效配置在启动阶段即失败。
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(configured.Trim(), out var timeZone))
        {
            throw new InvalidOperationException(
                $"站点时区「{configured.Trim()}」无效，请检查 Site:TimeZoneId（支持 IANA 或 Windows 时区 ID）。");
        }

        TimeZone = timeZone;
        Id = timeZone.Id;
    }

    /// <summary>站点当前生效的时区信息。</summary>
    public TimeZoneInfo TimeZone { get; }

    /// <summary>实际生效的时区 ID，便于诊断与界面展示。</summary>
    public string Id { get; }

    /// <summary>为测试或内部调用直接基于指定时区创建实例。</summary>
    /// <param name="timeZone">目标时区信息。</param>
    /// <returns>使用该时区的站点时区实例。</returns>
    public static SiteTimeZone ForTimeZone(TimeZoneInfo timeZone) => new(timeZone);

    /// <summary>把界面上填写的墙上时间按站点时区转换为 UTC；不存在的 DST 时间直接拒绝。</summary>
    /// <param name="localWallTime">界面填写的本地墙上时间，忽略其原有 Kind。</param>
    /// <returns>对应的 UTC 时间。</returns>
    /// <exception cref="ArgumentException">本地时间处于夏令时跳过的区间而不存在时抛出。</exception>
    public DateTimeOffset ToUtc(DateTime localWallTime)
    {
        // 输入按墙上时间处理为 Unspecified，再由站点时区赋予偏移。
        var unspecified = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
        if (TimeZone.IsInvalidTime(unspecified))
        {
            throw new ArgumentException(
                $"时间 {unspecified:yyyy-MM-dd HH:mm} 在站点时区 {Id} 中不存在（夏令时切换），请选择其他时间。");
        }

        return new DateTimeOffset(unspecified, TimeZone.GetUtcOffset(unspecified)).ToUniversalTime();
    }
}
