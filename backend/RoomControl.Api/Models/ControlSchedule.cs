namespace RoomControl.Api.Models;

/// <summary>定时控制任务；多间教室的同一次计划各自保留独立目标与执行历史。</summary>
public sealed class ControlSchedule
{
    /// <summary>计划任务主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>同一计划任务在多间教室产生的目标共享该 ID；为空表示旧版单目标任务。</summary>
    public Guid? GroupId { get; set; }
    /// <summary>关联的控制点映射主键。</summary>
    public Guid? JoinMappingId { get; set; }
    /// <summary>关联的控制点映射导航属性。</summary>
    public JoinMapping? JoinMapping { get; set; }
    /// <summary>教室名称快照。</summary>
    public string RoomName { get; set; } = string.Empty;
    /// <summary>控制点名称快照。</summary>
    public string JoinName { get; set; } = string.Empty;
    /// <summary>计划名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>计划是否启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>重复方式：Once 或 Weekly。</summary>
    public ScheduleKind Kind { get; set; }
    // 一次性任务的执行时刻；每周任务为 null。
    /// <summary>一次性任务的执行时刻；每周任务为 null。</summary>
    public DateTimeOffset? RunAtUtc { get; set; }
    // 星期位掩码，位号与 DayOfWeek 一致（周日为最低位）。
    /// <summary>每周任务的星期位掩码，位号与 DayOfWeek 一致（周日为最低位）。</summary>
    public int WeekdayMask { get; set; }
    // 每周任务在服务器本地时区的执行时刻。
    /// <summary>每周任务在服务器本地时区的执行时刻。</summary>
    public TimeSpan LocalTime { get; set; }
    // 下一次执行时间；暂停或执行完毕的一次性任务为 null。
    /// <summary>下一次执行时间；暂停或执行完毕的一次性任务为 null。</summary>
    public DateTimeOffset? NextRunAtUtc { get; set; }
}

/// <summary>一次性执行或按周重复执行。</summary>
public enum ScheduleKind
{
    /// <summary>仅执行一次。</summary>
    Once,
    /// <summary>按周重复。</summary>
    Weekly
}
