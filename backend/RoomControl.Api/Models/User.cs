namespace RoomControl.Api.Models;

/// <summary>用户凭据、角色和启用状态；密码仅以带独立盐的哈希形式存储。</summary>
public sealed class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = string.Empty;
    public byte[] PasswordHash { get; set; } = Array.Empty<byte>();
    public byte[] PasswordSalt { get; set; } = Array.Empty<byte>();
    // 密码变更时轮换；写入认证 Cookie 后即可让旧会话立即失效。
    public string SecurityStamp { get; set; } = NewSecurityStamp();

    public UserRole Role { get; set; } = UserRole.Viewer;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UpdatedAt { get; set; }

    private static string NewSecurityStamp() => Guid.NewGuid().ToString("N");
}
