using System.Net;

namespace RoomControl.Api.Services;

/// <summary>认证类日志的账号与来源：操作者记录成功登录的账号，对象记录来源 IP。</summary>
internal static class AuditLogAuthTarget
{
    /// <summary>登录接口写入成功登录的用户名，供审计中间件记录操作者。</summary>
    public const string UsernameItemKey = "AuditLog.Username";

    /// <summary>常见的反向代理客户端地址头；仅在连接来自本机回环地址时采信，避免被外部请求伪造。</summary>
    private static readonly string[] ProxyIpHeaders = ["X-Real-IP", "CF-Connecting-IP"];

    /// <summary>解析请求的操作者身份。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>操作者用户名，或 "anonymous"。</returns>
    public static string ResolveActor(HttpContext context)
    {
        // 登录请求完成时当前请求仍无身份，优先使用登录接口写入的账号。
        if (context.Items[UsernameItemKey] is string username && !string.IsNullOrWhiteSpace(username))
        {
            // 用户名由登录接口在认证成功时写入 HttpContext.Items。
            return username;
        }
        return context.User.Identity?.Name is { Length: > 0 } name ? name : "anonymous";
    }

    /// <summary>构造审计日志中的来源目标字符串。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>来源地址描述，无法解析时为空字符串。</returns>
    public static string Build(HttpContext context)
    {
        var address = ResolveClientAddress(context);
        return address is null ? string.Empty : $"IP {FormatAddress(address)}";
    }

    /// <summary>解析客户端真实 IP 地址。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>客户端 IP 地址。</returns>
    private static IPAddress? ResolveClientAddress(HttpContext context)
    {
        // 非本机连接直接采用 TCP 层地址；只有本机回环连接才可能是同机反向代理。
        var address = context.Connection.RemoteIpAddress;
        if (address is null || !IPAddress.IsLoopback(address))
        {
            return address;
        }

        // 同机反向代理可能只写 X-Real-IP / CF-Connecting-IP，而未转发 X-Forwarded-For。
        foreach (var header in ProxyIpHeaders)
        {
            if (TryParseIp(context.Request.Headers[header].ToString(), out var forwarded))
            {
                return forwarded;
            }
            // 头部缺失/非法时继续尝试下一个，全部失败则保留回环地址。
        }
        return address;
    }

    /// <summary>尝试将字符串解析为 IP 地址。</summary>
    /// <param name="value">IP 字符串。</param>
    /// <param name="address">解析成功时输出的地址。</param>
    /// <returns>若解析成功返回 <c>true</c>。</returns>
    private static bool TryParseIp(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        // 多级代理时值形如“客户端, 代理1, ...”，取第一个地址作为真实客户端。
        var first = value.Split(',')[0].Trim();
        if (first.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            !IPAddress.TryParse(first, out var parsed))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>统一显示为可读地址：IPv4 映射地址去前缀，本机 IPv6 回环显示为 127.0.0.1。</summary>
    /// <param name="address">原始 IP 地址。</param>
    /// <returns>规范化后的地址文本。</returns>
    private static string FormatAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }
        return IPAddress.IsLoopback(address) ? IPAddress.Loopback.ToString() : address.ToString();
    }
}
