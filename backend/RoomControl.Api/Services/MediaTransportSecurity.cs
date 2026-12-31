using System.Net;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>媒体宿主与网关内部通信的传输安全校验：限制端点协议与地址范围，并校验共享密钥最小长度。</summary>
public static class MediaTransportSecurity
{
    /// <summary>校验内部服务端点地址。</summary>
    /// <param name="value">待校验的配置值。</param>
    /// <param name="setting">配置项名称，用于错误消息。</param>
    /// <returns>解析后的绝对 URI。</returns>
    /// <remarks>
    /// 地址必须是根路径的 HTTP(S) URI，不允许携带用户信息、查询串或片段；明文 HTTP 仅允许 localhost 或回环 IP，
    /// 跨主机通信必须使用 HTTPS。校验失败抛出 <see cref="InvalidOperationException"/>。
    /// </remarks>
    public static Uri ValidateEndpoint(string? value, string setting)
    {
        // 仅接受无用户信息、无查询/片段、路径为根的绝对 HTTP(S) 地址，避免签名路径或主机被注入。
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/")
            throw new InvalidOperationException($"{setting} 必须是有效的 HTTP(S) 地址。");

        // 明文 HTTP 只允许本机回环地址，防止共享密钥与媒体内容跨网段明文传输。
        if (uri.Scheme == Uri.UriSchemeHttp &&
            !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(uri.Host, out var address) || !IPAddress.IsLoopback(address)))
            throw new InvalidOperationException($"{setting} 使用 HTTP 时必须是 loopback 地址；跨主机必须使用 HTTPS。");

        return uri;
    }

    /// <summary>校验内部通信共享密钥。</summary>
    /// <param name="value">待校验的密钥配置值。</param>
    /// <param name="setting">配置项名称，用于错误消息。</param>
    /// <returns>校验通过的原始密钥。</returns>
    /// <remarks>密钥不能为空白，且 UTF-8 编码后必须至少 32 字节，否则抛出 <see cref="InvalidOperationException"/>。</remarks>
    public static string ValidateKey(string? value, string setting) =>
        InternalHttpSecurity.ValidateSharedKey(value, setting);

    /// <summary>判断密钥是否属于文档示例或常见占位符。</summary>
    /// <param name="value">待检查的密钥文本。</param>
    /// <returns>属于占位符时返回 true。</returns>
    public static bool IsPlaceholderKey(string? value) =>
        InternalHttpSecurity.IsPlaceholderKey(value);
}
