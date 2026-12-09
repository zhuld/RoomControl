namespace RoomControl.Api.Models;

/// <summary>单次自动任务执行结果；随所属任务目标一起删除。</summary>
public sealed class ScheduleExecution
{
    /// <summary>执行记录主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属计划任务的主键。</summary>
    public Guid ScheduleId { get; set; }
    /// <summary>所属计划任务导航属性。</summary>
    public ControlSchedule Schedule { get; set; } = null!;
    /// <summary>计划执行时间（UTC）。</summary>
    public DateTimeOffset ScheduledAtUtc { get; set; }
    /// <summary>执行完成时间（UTC），可为空。</summary>
    public DateTimeOffset? CompletedAtUtc { get; set; }
    // Pending（执行中）、Succeeded 或 Failed。
    /// <summary>执行状态：Pending（执行中）、Succeeded 或 Failed。</summary>
    public string Status { get; set; } = "Pending";
    /// <summary>执行错误信息，成功时为 null。</summary>
    public string? Error { get; set; }
}
