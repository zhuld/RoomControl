using System.Globalization;

namespace RoomControl.Api.Services;

/// <summary>楼层名称排序规则：按中文区域设置排序，并支持数字自然顺序（如 2 层排在 10 层前）。</summary>
public static class FloorOrdering
{
    private static readonly CompareInfo ChineseCompareInfo = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

    /// <summary>供楼栋/楼层列表排序复用的中文数字感知比较器。</summary>
    public static IComparer<string> NameComparer { get; } = Comparer<string>.Create(
        (left, right) => ChineseCompareInfo.Compare(
            left,
            right,
            CompareOptions.NumericOrdering | CompareOptions.IgnoreCase));
}
