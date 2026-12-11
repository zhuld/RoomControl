namespace RoomControl.Api.Models;

/// <summary>手动任务：把多间教室的同名控制点聚合为一个总览按钮，点击即批量下发。</summary>
public sealed class ManualTask
{
    /// <summary>手动任务主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>任务名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>创建时的控制点名称快照，用于列表与总览按钮显示。</summary>
    public string JoinName { get; set; } = string.Empty;
    /// <summary>执行前是否要求操作员二次确认。</summary>
    public bool ConfirmBeforeRun { get; set; } = true;
    /// <summary>任务在列表中的显示顺序。</summary>
    public int SortOrder { get; set; }
    /// <summary>乐观并发版本；每次定义或排序变更递增。</summary>
    public int Version { get; set; }
    /// <summary>任务覆盖的教室与控制点目标集合。</summary>
    public List<ManualTaskTarget> Targets { get; set; } = [];
}

/// <summary>手动任务覆盖的一间教室及其中一个控制点。</summary>
public sealed class ManualTaskTarget
{
    /// <summary>目标主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属手动任务的主键。</summary>
    public Guid ManualTaskId { get; set; }
    /// <summary>所属手动任务导航属性。</summary>
    public ManualTask ManualTask { get; set; } = null!;
    /// <summary>关联的控制点映射主键。</summary>
    public Guid? JoinMappingId { get; set; }
    /// <summary>关联的控制点映射导航属性。</summary>
    public JoinMapping? JoinMapping { get; set; }
    /// <summary>教室名称快照，控制点删除后仍可识别历史目标。</summary>
    public string RoomName { get; set; } = string.Empty;
    /// <summary>控制点名称快照。</summary>
    public string JoinName { get; set; } = string.Empty;
}

/// <summary>一次手动任务执行的汇总结果；随所属任务一起删除。</summary>
public sealed class ManualTaskExecution
{
    /// <summary>执行记录主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属手动任务的主键。</summary>
    public Guid ManualTaskId { get; set; }
    /// <summary>所属手动任务导航属性。</summary>
    public ManualTask ManualTask { get; set; } = null!;
    /// <summary>执行开始时间（UTC）。</summary>
    public DateTimeOffset StartedAtUtc { get; set; }
    /// <summary>执行完成时间（UTC），可为空。</summary>
    public DateTimeOffset? CompletedAtUtc { get; set; }
    /// <summary>成功的目标数量。</summary>
    public int SucceededCount { get; set; }
    /// <summary>失败的目标数量。</summary>
    public int FailedCount { get; set; }
    /// <summary>Succeeded（全部成功）、Partial（部分失败）或 Failed（全部失败）。</summary>
    public string Status { get; set; } = "Pending";
    /// <summary>失败教室与原因摘要，全部成功时为 null。</summary>
    public string? Error { get; set; }
}
