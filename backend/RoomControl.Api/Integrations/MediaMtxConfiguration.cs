using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Integrations;

/// <summary>读取并校验 MediaMTX 控制 API 的配置地址。</summary>
public static class MediaMtxConfiguration
{
    /// <summary>配置键：MediaMTX Control API 的基础地址。</summary>
    private const string ApiUrlKey = "Camera:MediaMtxApiUrl";

    /// <summary>读取 <c>Camera:MediaMtxApiUrl</c> 并去除末尾斜杠。</summary>
    /// <exception cref="InvalidOperationException">未配置地址，或地址不是不含查询串/片段的 HTTP/HTTPS 绝对地址。</exception>
    public static string GetApiUrl(IConfiguration configuration)
    {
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
