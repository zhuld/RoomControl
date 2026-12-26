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
    /// <summary>编译时常量；初始化值为 "dp:v1:"。</summary>
    private const string Prefix = "dp:v1:";
    /// <summary>保存所属实例的protector状态。</summary>
    private readonly IDataProtector _protector;
    /// <summary>保存所属实例的logger状态。</summary>
    private readonly ILogger<CameraSecretProtector> _logger;

    /// <summary>执行Camera Secret Protector的具体处理。</summary>
    public CameraSecretProtector(
        IDataProtectionProvider provider,
        ILogger<CameraSecretProtector> logger)
    {
        _protector = provider.CreateProtector("RoomControl.CameraPassword.v1");
        _logger = logger;
    }

    /// <summary>执行Protect的具体处理。</summary>
    public string Protect(string plaintext) =>
        string.IsNullOrEmpty(plaintext)
            ? string.Empty
            : Prefix + _protector.Protect(plaintext);

    /// <summary>判断是否满足Is Protected条件。</summary>
    public bool IsProtected(string stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>执行Unprotect的具体处理。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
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
