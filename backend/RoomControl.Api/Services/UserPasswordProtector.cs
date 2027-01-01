using System.Security.Cryptography;
using System.Text;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>账号密码的哈希、校验、长度策略与会话安全戳生成。</summary>
internal static class UserPasswordProtector
{
    /// <summary>PBKDF2-HMAC-SHA256 迭代次数；与 16 字节随机盐、32 字节输出配合。</summary>
    private const int Iterations = 210_000;
    // 固定占位盐与哈希：不存在用户时仍执行相同 KDF，且每次进程重启值不变，
    // 避免因盐不同导致的任何可测时序差异。
    /// <summary>固定 16 字节占位盐，用于账号不存在时执行与真实账号相同的 KDF。</summary>
    private static readonly byte[] PlaceholderSalt = new byte[16];
    /// <summary>固定 32 字节占位哈希，与占位盐配合维持等时校验路径。</summary>
    private static readonly byte[] PlaceholderHash = new byte[32];

    /// <summary>校验密码是否与账号哈希匹配；不存在用户时也执行固定占位哈希与固定时间比较。</summary>
    public static bool IsMatch(User? user, string? password)
    {
        // 超长密码直接拒绝，避免无效凭据驱动代价高昂的 KDF。
        if (password is { Length: > Limits.MaxPasswordLength })
        {
            return false;
        }

        // 不存在用户时使用固定占位盐和哈希，仍执行相同的 KDF 与固定时间比较。
        var salt = user?.PasswordSalt ?? PlaceholderSalt;
        var expectedHash = user?.PasswordHash ?? PlaceholderHash;
        // 候选哈希与预期值使用 FixedTimeEquals 比较，避免逐字节时序泄露。
        var candidate = HashPassword(password ?? string.Empty, salt);
        return CryptographicOperations.FixedTimeEquals(candidate, expectedHash);
    }

    /// <summary>按角色校验密码长度：管理员要求更长最小长度，所有角色共用最大长度。</summary>
    public static void EnsureLength(string password, UserRole role)
    {
        // 管理员与普通用户使用不同的最小长度阈值。
        var minimum = role == UserRole.Admin ? Limits.MinAdminPasswordLength : Limits.MinPasswordLength;
        if (password.Length < minimum)
        {
            throw new ArgumentException(role == UserRole.Admin
                ? $"管理员密码长度至少需要 {minimum} 个字符。"
                : $"密码长度至少需要 {minimum} 个字符。");
        }
        if (password.Length > Limits.MaxPasswordLength)
        {
            throw new ArgumentException($"密码长度不能超过 {Limits.MaxPasswordLength} 个字符。");
        }
    }

    /// <summary>为账号生成新随机盐、重算密码哈希并轮换安全戳。</summary>
    /// <remarks>调用方在提交账号变更后需吊销该用户的实时连接，使旧会话立即失效。</remarks>
    public static void SetPassword(User user, string password)
    {
        // 每次设置密码都生成新的 16 字节随机盐。
        var salt = RandomNumberGenerator.GetBytes(16);
        // 写入哈希、盐并轮换安全戳，使旧会话失效。
        user.PasswordHash = HashPassword(password, salt);
        user.PasswordSalt = salt;
        user.SecurityStamp = NewSecurityStamp();
    }

    /// <summary>生成新的会话安全戳，用于密码变更或退出登录后吊销既有 Cookie。</summary>
    public static string NewSecurityStamp() => Guid.NewGuid().ToString("N");

    /// <summary>使用 PBKDF2-HMAC-SHA256、固定迭代次数和指定盐派生 32 字节密码哈希。</summary>
    private static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
}
