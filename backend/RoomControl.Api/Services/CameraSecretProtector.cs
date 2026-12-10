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
    private const string Prefix = "dp:v1:";
    private readonly IDataProtector _protector;
    private readonly ILogger<CameraSecretProtector> _logger;

    public CameraSecretProtector(
        IDataProtectionProvider provider,
        ILogger<CameraSecretProtector> logger)
    {
        _protector = provider.CreateProtector("RoomControl.CameraPassword.v1");
        _logger = logger;
    }

    public string Protect(string plaintext) =>
        string.IsNullOrEmpty(plaintext)
            ? string.Empty
            : Prefix + _protector.Protect(plaintext);

    public bool IsProtected(string stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix, StringComparison.Ordinal);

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
