namespace RoomControl.Api.Models;

/// <summary>用户凭据、角色和启用状态；密码仅以带独立盐的哈希形式存储。</summary>
public sealed class User
{
    /// <summary>用户主键。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>登录用户名，全局唯一。</summary>
    public string Username { get; set; } = string.Empty;
    /// <summary>密码的 PBKDF2 哈希值。</summary>
    public byte[] PasswordHash { get; set; } = Array.Empty<byte>();
    /// <summary>密码哈希使用的独立盐值。</summary>
    public byte[] PasswordSalt { get; set; } = Array.Empty<byte>();
    // 密码变更时轮换；写入认证 Cookie 后即可让旧会话立即失效。
    /// <summary>安全戳，密码变更时轮换；写入认证 Cookie 后旧会话立即失效。</summary>
    public string SecurityStamp { get; set; } = NewSecurityStamp();
    /// <summary>该用户的界面偏好 JSON；不与浏览器或其他用户共享。</summary>
    public string? UiPreferencesJson { get; set; }

    /// <summary>用户角色，默认观看员。</summary>
    public UserRole Role { get; set; } = UserRole.Viewer;
    /// <summary>账号是否启用。</summary>
    public bool IsActive { get; set; } = true;
    /// <summary>账号创建时间（UTC）。</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>账号最后更新时间（UTC），可为空。</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>生成新的安全戳字符串。</summary>
    private static string NewSecurityStamp() => Guid.NewGuid().ToString("N");
}
