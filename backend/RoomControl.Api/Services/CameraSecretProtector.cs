using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace RoomControl.Api.Services;

/// <summary>对摄像头登录密码做对称加密；数据库不再保存明文凭据。</summary>
public interface ICameraSecretProtector
{
    /// <summary>加密明文密码；空字符串保持为空。</summary>
    string Protect(string plaintext);

    /// <summary>解密已保存的密码；无前缀的值视为旧版明文并原样返回。</summary>
    string Unprotect(string stored);

    /// <summary>判断已保存的值是否为本类生成的密文。</summary>
    bool IsProtected(string stored);
}

/// <summary>
/// 基于 ASP.NET Core Data Protection 的摄像头凭据保护。
/// 密文带版本前缀，升级算法或密钥轮换时可以识别并兼容旧数据。
/// </summary>
public sealed class CameraSecretProtector : ICameraSecretProtector
{
    /// <summary>密文版本前缀，用于识别本类生成的密文并支持后续算法或密钥轮换。</summary>
    private const string Prefix = "dp:v1:";
    /// <summary>基于固定用途字符串创建的 Data Protection 保护器。</summary>
    private readonly IDataProtector _protector;
    /// <summary>解密失败时记录告警日志。</summary>
    private readonly ILogger<CameraSecretProtector> _logger;

    /// <summary>创建摄像头密码保护器；密钥环由 ASP.NET Core Data Protection 管理。</summary>
    /// <param name="provider">Data Protection 提供器。</param>
    /// <param name="logger">日志记录器。</param>
    public CameraSecretProtector(
        IDataProtectionProvider provider,
        ILogger<CameraSecretProtector> logger)
    {
        _protector = provider.CreateProtector("RoomControl.CameraPassword.v1");
        _logger = logger;
    }

    /// <summary>加密明文密码并加上版本前缀；空密码返回空字符串。</summary>
    /// <param name="plaintext">明文密码。</param>
    /// <returns>带 <c>dp:v1:</c> 前缀的密文。</returns>
    public string Protect(string plaintext) =>
        string.IsNullOrEmpty(plaintext)
            ? string.Empty
            : Prefix + _protector.Protect(plaintext);

    /// <summary>判断已保存的值是否带版本前缀，即由本类加密生成。</summary>
    /// <param name="stored">数据库中保存的密码字段值。</param>
    /// <returns>是密文时返回 <c>true</c>。</returns>
    public bool IsProtected(string stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>解密已保存的密码；无前缀的旧版明文原样返回，密钥环失效时返回空字符串并记录警告。</summary>
    /// <param name="stored">数据库中保存的密码字段值。</param>
    /// <returns>明文密码；无法解密时为空字符串。</returns>
    /// <remarks>解密失败按未设置密码处理，避免把无法识别的密文当作密码发送给摄像头设备。</remarks>
    public string Unprotect(string stored)
    {
        if (!IsProtected(stored))
        {
            // 旧版本直接保存明文；读取时原样返回，下次保存会自动转为密文。
            return stored;
        }

        try
        {
            return _protector.Unprotect(stored[Prefix.Length..]);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            // 密钥环丢失或更换后无法解密：按未配置密码处理，避免把密文当密码发给设备。
            _logger.LogWarning(
                exception,
                "Failed to unprotect a camera credential; the data protection key ring may have changed.");
            return string.Empty;
        }
    }
}
