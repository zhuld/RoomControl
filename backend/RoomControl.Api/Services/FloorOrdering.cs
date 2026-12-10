using System.Globalization;

namespace RoomControl.Api.Services;

public static class FloorOrdering
{
    private static readonly CompareInfo ChineseCompareInfo = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

    public static IComparer<string> NameComparer { get; } = Comparer<string>.Create(
        (left, right) => ChineseCompareInfo.Compare(
            left,
            right,
            CompareOptions.NumericOrdering | CompareOptions.IgnoreCase));
}
