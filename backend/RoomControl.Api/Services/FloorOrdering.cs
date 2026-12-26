using System.Globalization;

namespace RoomControl.Api.Services;

/// <summary>表示Floor Ordering相关的数据和职责。</summary>
public static class FloorOrdering
{
    /// <summary>保存用于Chinese Compare Info的类型级状态。</summary>
    private static readonly CompareInfo ChineseCompareInfo = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

    /// <summary>获取或设置NameComparer的当前值。</summary>
    public static IComparer<string> NameComparer { get; } = Comparer<string>.Create(
        (left, right) => ChineseCompareInfo.Compare(
            left,
            right,
            CompareOptions.NumericOrdering | CompareOptions.IgnoreCase));
}
