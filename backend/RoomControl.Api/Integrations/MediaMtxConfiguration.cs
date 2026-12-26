using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Integrations;

/// <summary>表示Media Mtx Configuration相关的数据和职责。</summary>
internal static class MediaMtxConfiguration
{
    /// <summary>编译时常量；初始化值为 "Camera:MediaMtxApiUrl"。</summary>
    private const string ApiUrlKey = "Camera:MediaMtxApiUrl";

    /// <summary>获取Api Url。</summary>
    public static string GetApiUrl(IConfiguration configuration)
    {
        // value：经判断或转换后的单个值。
        var value = configuration[ApiUrlKey]?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"缺少 {ApiUrlKey}，请在 appsettings 或环境变量中配置 MediaMTX Control API 地址。");
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException(
                $"{ApiUrlKey} 必须是有效的 HTTP 或 HTTPS 基础地址，且不能包含查询字符串或片段。");
        }

        return value.TrimEnd('/');
    }
}
