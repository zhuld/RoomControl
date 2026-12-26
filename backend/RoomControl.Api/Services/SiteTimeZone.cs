namespace RoomControl.Api.Services;

/// <summary>
/// 站点时区。任务时间在界面上按站点本地时间填写，存储与 Quartz 触发统一使用 UTC。
/// 未配置 <c>Site:TimeZoneId</c> 时沿用服务器本地时区，保持旧部署行为。
/// </summary>
public sealed class SiteTimeZone
{
    /// <summary>执行Site Time Zone的具体处理。</summary>
    private SiteTimeZone(TimeZoneInfo timeZone)
    {
        TimeZone = timeZone;
        Id = timeZone.Id;
    }

    /// <summary>执行Site Time Zone的具体处理。</summary>
    public SiteTimeZone(IConfiguration configuration)
    {
        // configured：从配置中读取的值。
        var configured = configuration["Site:TimeZoneId"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            TimeZone = TimeZoneInfo.Local;
            Id = TimeZoneInfo.Local.Id;
            return;
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(configured.Trim(), out var timeZone))
        {
            throw new InvalidOperationException(
                $"站点时区「{configured.Trim()}」无效，请检查 Site:TimeZoneId（支持 IANA 或 Windows 时区 ID）。");
        }

        TimeZone = timeZone;
        Id = timeZone.Id;
    }

    /// <summary>获取或设置TimeZone的当前值。</summary>
    public TimeZoneInfo TimeZone { get; }

    /// <summary>实际生效的时区 ID，便于诊断与界面展示。</summary>
    public string Id { get; }

    /// <summary>执行For Time Zone的具体处理。</summary>
    public static SiteTimeZone ForTimeZone(TimeZoneInfo timeZone) => new(timeZone);

    /// <summary>把界面上填写的墙上时间按站点时区转换为 UTC；不存在的 DST 时间直接拒绝。</summary>
    public DateTimeOffset ToUtc(DateTime localWallTime)
    {
        // unspecified：保存unspecified值。
        var unspecified = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
        if (TimeZone.IsInvalidTime(unspecified))
        {
            throw new ArgumentException(
                $"时间 {unspecified:yyyy-MM-dd HH:mm} 在站点时区 {Id} 中不存在（夏令时切换），请选择其他时间。");
        }

        return new DateTimeOffset(unspecified, TimeZone.GetUtcOffset(unspecified)).ToUniversalTime();
    }
}
