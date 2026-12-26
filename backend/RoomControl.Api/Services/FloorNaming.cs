using System.Text.RegularExpressions;

namespace RoomControl.Api.Services;

/// <summary>从站点已有楼层名推导批量创建楼层时的命名后缀，例如「1F」「一层」。</summary>
public static partial class FloorNaming
{
    /// <summary>楼层命名的默认后缀。</summary>
    public const string DefaultSuffix = "楼";

    /// <summary>去掉楼层名开头的数字（阿拉伯或中文），保留后缀；无法识别时使用默认后缀。</summary>
    /// <param name="sample">示例楼层名。</param>
    /// <returns>推导出的后缀。</returns>
    public static string InferSuffix(string? sample)
    {
        // trimmed：保存trimmed值。
        var trimmed = sample?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            // DefaultSuffix：保存Default Suffix值。
            return DefaultSuffix;
        }

        // match：正则匹配或地址匹配结果。
        var match = NumberPrefix().Match(trimmed);
        return match.Success ? match.Groups["suffix"].Value.Trim() : DefaultSuffix;
    }

    /// <summary>匹配楼层名开头数字并提取后缀的正则表达式。</summary>
    /// <summary>执行Number Prefix的具体处理。</summary>
    [GeneratedRegex(@"^(?:第)?[0-9一二三四五六七八九十百千万零〇]*(?<suffix>[^0-9一二三四五六七八九十百千万零〇].*)$")]
    private static partial Regex NumberPrefix();
}
