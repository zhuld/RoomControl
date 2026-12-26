using System.Net;

namespace RoomControl.Api.Services;

/// <summary>认证类日志的账号与来源：操作者记录成功登录的账号，对象记录来源 IP。</summary>
internal static class AuditLogAuthTarget
{
    /// <summary>登录接口写入成功登录的用户名，供审计中间件记录操作者。</summary>
    public const string UsernameItemKey = "AuditLog.Username";

    // 常见的反向代理客户端地址头；仅在连接来自本机代理时采信，避免被外部伪造。
    /// <summary>常见的反向代理客户端地址头；仅在连接来自本机代理时采信。</summary>
    private static readonly string[] ProxyIpHeaders = ["X-Real-IP", "CF-Connecting-IP"];

    /// <summary>解析请求的操作者身份。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>操作者用户名，或 "anonymous"。</returns>
    public static string ResolveActor(HttpContext context)
    {
        // 登录请求完成时当前请求仍无身份，优先使用登录接口写入的账号。
        if (context.Items[UsernameItemKey] is string username && !string.IsNullOrWhiteSpace(username))
        {
            // username：保存username值。
            return username;
        }
        return context.User.Identity?.Name is { Length: > 0 } name ? name : "anonymous";
    }

    /// <summary>构造审计日志中的来源目标字符串。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>来源地址描述，无法解析时为空字符串。</returns>
    public static string Build(HttpContext context)
    {
        // address：保存address值。
        var address = ResolveClientAddress(context);
        return address is null ? string.Empty : $"IP {FormatAddress(address)}";
    }

    /// <summary>解析客户端真实 IP 地址。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>客户端 IP 地址。</returns>
    private static IPAddress? ResolveClientAddress(HttpContext context)
    {
        // address：保存address值。
        var address = context.Connection.RemoteIpAddress;
        if (address is null || !IPAddress.IsLoopback(address))
        {
            // address：保存address值。
            return address;
        }

        // 同机反向代理可能只写 X-Real-IP / CF-Connecting-IP，而未转发 X-Forwarded-For。
        foreach (var header in ProxyIpHeaders)
        {
            if (TryParseIp(context.Request.Headers[header].ToString(), out var forwarded))
            {
                // forwarded：保存forwarded值。
                return forwarded;
            }
        }
        // address：保存address值。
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

        // first：保存first值。
        var first = value.Split(',')[0].Trim();
        if (first.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            !IPAddress.TryParse(first, out var parsed))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    // 统一显示为可读地址：IPv4 映射地址去前缀，本机 IPv6 回环显示为 127.0.0.1。
    private static string FormatAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }
        return IPAddress.IsLoopback(address) ? IPAddress.Loopback.ToString() : address.ToString();
    }
}
