using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>测试用摄像头密码加密器；每次运行生成独立密钥，避免测试之间互相影响。</summary>
internal static class TestSecrets
{
    /// <summary>保存用于Protector的类型级状态。</summary>
    public static readonly ICameraSecretProtector Protector =
        new CameraSecretProtector(new EphemeralDataProtectionProvider(), NullLogger<CameraSecretProtector>.Instance);
}
