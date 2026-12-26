namespace RoomControl.Api.Models;

/// <summary>不可变的操作审计记录。</summary>
public sealed class AuditLog
{
    // 列长度统一定义在这里，数据库映射与写入截断共用同一组上限。
    /// <summary>类别字段最大长度。</summary>
    public const int CategoryMaxLength = 32;
    /// <summary>动作字段最大长度。</summary>
    public const int ActionMaxLength = 300;
    /// <summary>目标字段最大长度。</summary>
    public const int TargetMaxLength = 512;
    /// <summary>执行者字段最大长度。</summary>
    public const int ActorMaxLength = 60;

    /// <summary>审计记录主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>审计类别，如 authentication/configuration/control 等。</summary>
    public string Category { get; set; } = string.Empty;
    /// <summary>操作动作描述。</summary>
    public string Action { get; set; } = string.Empty;
    // 被操作对象的可读名称，例如「控制点「上课」」；无法解析时为空。
    /// <summary>被操作对象的可读名称，无法解析时为空。</summary>
    public string Target { get; set; } = string.Empty;
    /// <summary>执行操作的用户名。</summary>
    public string Actor { get; set; } = string.Empty;
    /// <summary>HTTP 状态码或自定义状态码。</summary>
    public int StatusCode { get; set; }
    /// <summary>操作发生的 UTC 时间。</summary>
    public DateTimeOffset OccurredAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>表示Audit Log Categories相关的数据和职责。</summary>
public static class AuditLogCategories
{
    /// <summary>认证相关的审计类别。</summary>
    public const string Authentication = "authentication";
    /// <summary>配置变更相关的审计类别。</summary>
    public const string Configuration = "configuration";
    /// <summary>摄像头云台控制相关的审计类别。</summary>
    public const string Camera = "camera";
    /// <summary>控制指令相关的审计类别。</summary>
    public const string Control = "control";
    // 「任务」分类：定时任务与手动任务的改动，以及定时任务的每次下发指令。
    // 保留历史存储值 schedule，兼容既有日志记录与筛选参数。
    /// <summary>任务相关的审计类别（历史存储值 schedule）。</summary>
    public const string Schedule = "schedule";
    // 设备上报引起的控制点电平变化单独归类，便于与控制指令区分。
    /// <summary>设备状态上报相关的审计类别。</summary>
    public const string State = "state";
    // 中控连接与断开由后台自动产生，单独归类便于排查网络问题。
    /// <summary>中控连接与断开相关的审计类别。</summary>
    public const string Connection = "connection";

    /// <summary>判断给定字符串是否为已知的审计类别。</summary>
    /// <param name="category">待判断的类别字符串。</param>
    /// <returns>若为已知类别返回 <c>true</c>。</returns>
    public static bool Contains(string category) =>
        category is Authentication or Configuration or Camera or Control or Schedule or State or Connection;
}
