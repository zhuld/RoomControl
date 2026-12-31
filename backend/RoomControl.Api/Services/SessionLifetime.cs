using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>会话寿命配置与过期判断，供 Cookie 校验与 SignalR 长连接复核共用。</summary>
public static class SessionLifetime
{
    /// <summary>Cookie 滑动过期时长；已建立的 SignalR 连接最长按该时长复核。</summary>
    public static readonly TimeSpan SlidingLifetime = TimeSpan.FromHours(8);

    /// <summary>SignalR 连接建立时间写入 HttpContext/Hub Items 的键名。</summary>
    public const string ConnectionStartedItemKey = "RoomControl.Session.ConnectionStartedUtc";

    /// <summary>读取绝对会话寿命配置（1–168 小时，默认 24 小时）。</summary>
    /// <param name="configuration">应用配置，可为空。</param>
    /// <returns>绝对会话寿命。</returns>
    public static TimeSpan GetAbsoluteLifetime(IConfiguration? configuration) =>
        TimeSpan.FromHours(Math.Clamp(
            configuration?.GetValue("Authentication:AbsoluteSessionLifetimeHours", 24) ?? 24, 1, 168));

    /// <summary>解析会话签发时间声明（Unix 秒）。</summary>
    /// <param name="principal">当前用户主体。</param>
    /// <returns>解析成功时返回 Unix 秒；缺失或非法时返回 null。</returns>
    public static long? GetIssuedUnix(ClaimsPrincipal? principal)
    {
        var value = principal?.FindFirst(UserService.SessionIssuedClaimType)?.Value;
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var issued)
            ? issued
            : null;
    }

    /// <summary>
    /// 判断长连接是否已超过绝对会话寿命或连接最长存活时间。
    /// 旧 Cookie 缺少签发时间时只按连接建立时间限制，避免永久保活。
    /// </summary>
    /// <param name="issuedUnix">会话签发时间（Unix 秒），旧 Cookie 为 null。</param>
    /// <param name="connectedAtUtc">连接建立时间（UTC）。</param>
    /// <param name="now">当前 UTC 时间。</param>
    /// <param name="absoluteLifetime">绝对会话寿命。</param>
    /// <returns>已过期时返回 true。</returns>
    public static bool IsExpired(
        long? issuedUnix,
        DateTimeOffset connectedAtUtc,
        DateTimeOffset now,
        TimeSpan absoluteLifetime)
    {
        if (issuedUnix is { } issued &&
            now - DateTimeOffset.FromUnixTimeSeconds(issued) > absoluteLifetime)
        {
            return true;
        }

        return now - connectedAtUtc > SlidingLifetime;
    }
}
