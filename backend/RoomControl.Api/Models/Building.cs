namespace RoomControl.Api.Models;

/// <summary>站点内的楼栋；楼层通过 BuildingId 归属该楼栋。</summary>
public sealed class Building
{
    /// <summary>楼栋主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>楼栋名称，用于列表显示与排序。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>楼栋在楼栋列表中的显示顺序。</summary>
    public int SortOrder { get; set; }
    /// <summary>所属楼层集合。</summary>
    public ICollection<Floor> Floors { get; set; } = new List<Floor>();
}

/// <summary>楼栋下可供教室选择的楼层。</summary>
public sealed class Floor
{
    /// <summary>楼层主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>所属楼栋的主键。</summary>
    public Guid BuildingId { get; set; }
    /// <summary>所属楼栋导航属性。</summary>
    public Building Building { get; set; } = null!;
    /// <summary>楼层名称，重命名时会同步更新所属教室的楼层快照。</summary>
    public string Name { get; set; } = string.Empty;
}
