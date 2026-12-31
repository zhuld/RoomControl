namespace RoomControl.Api.Models;

/// <summary>将界面控制项关联到中控发送、状态反馈和可选使能 Join。</summary>
public sealed class JoinMapping
{
    /// <summary>控制点映射主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属中控的主键。</summary>
    public Guid ControllerId { get; set; }
    /// <summary>所属中控导航属性。</summary>
    public Controller Controller { get; set; } = null!;
    /// <summary>控制点显示名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Join 的信号类型。</summary>
    public JoinKind Kind { get; set; }
    /// <summary>发送控制指令的 Join 号。</summary>
    public int SendJoinNumber { get; set; }
    /// <summary>读取状态反馈的 Join 号。</summary>
    public int StateJoinNumber { get; set; }
    /// <summary>可选使能 Join 号，0 表示未配置，此时默认允许操作。</summary>
    public int EnableJoinNumber { get; set; }
    /// <summary>操作该控制点前是否弹出确认弹窗，默认开启。</summary>
    public bool ShowConfirmationPopup { get; set; } = true;
    /// <summary>控制台按钮的显示顺序，由配置页拖拽排序维护。</summary>
    public int SortOrder { get; set; }
    /// <summary>乐观并发版本；每次配置变更递增。</summary>
    public int Version { get; set; }
}

/// <summary>Join 的信号类型。</summary>
public enum JoinKind
{
    /// <summary>数字型 Join。</summary>
    Digital,
    /// <summary>模拟型 Join，值为 16 位无符号整数。</summary>
    Analog,
    /// <summary>串口型 Join，值为 ASCII 文本。</summary>
    Serial
}
