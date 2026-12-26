using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证批量创建楼层时能从已有命名推导后缀。</summary>
public sealed class FloorNamingTests
{
    [Theory]
    [InlineData("1F", "F")]
    [InlineData("10f", "f")]
    [InlineData("一层", "层")]
    [InlineData("第2层", "层")]
    [InlineData("1楼", "楼")]
    [InlineData("F", "F")]
    [InlineData("1", FloorNaming.DefaultSuffix)]
    /// <summary>执行Infer Suffix_Removes Leading Floor Number的具体处理。</summary>
    [InlineData("", FloorNaming.DefaultSuffix)]
    /// <summary>执行Infer Suffix_Removes Leading Floor Number的具体处理。</summary>
    [InlineData(null, FloorNaming.DefaultSuffix)]
    public void InferSuffix_RemovesLeadingFloorNumber(string? sample, string expected) =>
        Assert.Equal(expected, FloorNaming.InferSuffix(sample));

    /// <summary>执行Name Comparer_Sorts Floor Numbers Numerically的具体处理。</summary>
    [Fact]
    public void NameComparer_SortsFloorNumbersNumerically()
    {
        // names：保存names值。
        var names = new[] { "1F", "10F", "2F", "11F", "3F" };

        Assert.Equal(
            new[] { "1F", "2F", "3F", "10F", "11F" },
            names.OrderBy(name => name, FloorOrdering.NameComparer));
    }
}
