using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace RoomControl.Api.Services;

/// <summary>
/// 为 MediaMTX 录像路径经本机 RTSP 中转读取预览路径签发令牌。
/// 令牌使用持久化的 Data Protection 密钥环加密并绑定教室主键，进程重启后仍可校验，
/// 避免仅凭 MediaMTX 自报的回环 IP 放行匿名 RTSP 读取。
/// </summary>
public sealed class MediaMtxRelayTokenStore
{
    /// <summary>允许校验的最大令牌长度，避免超长输入进入解密流程。</summary>
    private const int MaxTokenLength = 1024;
    /// <summary>绑定教室主键的 Data Protection 保护器。</summary>
    private readonly IDataProtector _protector;

    /// <summary>创建录像中转令牌存储。</summary>
    /// <param name="provider">ASP.NET Core Data Protection 提供器。</param>
    public MediaMtxRelayTokenStore(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("RoomControl.MediaRelayToken.v1");
    }

    /// <summary>为指定教室签发录像中转读取令牌。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <returns>URL 安全的加密令牌。</returns>
    public string Issue(Guid roomId) => _protector.Protect(roomId.ToString("N"));

    /// <summary>校验令牌是否有效且绑定到指定教室。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="token">请求中携带的令牌。</param>
    /// <returns>令牌有效且教室匹配时返回 true。</returns>
    public bool Validate(Guid roomId, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        try
        {
            var decoded = _protector.Unprotect(token);
            var expected = roomId.ToString("N");
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(decoded),
                Encoding.UTF8.GetBytes(expected));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
