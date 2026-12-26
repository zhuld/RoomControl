using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>负责用户认证、密码哈希、角色维护和账号生命周期校验。</summary>
public sealed class UserService
{
    /// <summary>认证 Cookie 中的安全戳声明；密码变更后与服务端不一致即拒绝旧会话。</summary>
    public const string SecurityStampClaimType = "security_stamp";

    /// <summary>编译时常量；初始化值为 210_000。</summary>
    private const int Iterations = 210_000;
    // 固定占位盐与哈希：不存在用户时仍执行相同 KDF，且每次进程重启值不变，
    // 避免因盐不同导致的任何可测时序差异。
    private static readonly byte[] PlaceholderSalt = new byte[16];
    /// <summary>保存用于Placeholder Hash的类型级状态。</summary>
    private static readonly byte[] PlaceholderHash = new byte[32];
    /// <summary>保存所属实例的db状态。</summary>
    private readonly ControlDbContext _db;
    /// <summary>保存所属实例的connections状态。</summary>
    private readonly RealtimeConnectionRegistry? _connections;

    /// <summary>在请求管道中启用r Service。</summary>
    public UserService(ControlDbContext db, RealtimeConnectionRegistry? connections = null)
    {
        _db = db;
        _connections = connections;
    }

    /// <summary>校验凭据；成功返回当前角色与规范化用户名，失败或账号停用返回 <c>null</c>。</summary>
    public (UserRole Role, string Username, string SecurityStamp, Guid UserId)? Authenticate(string? username, string? password)
    {
        // user：保存user值。
        var user = FindActiveUser(username, password);
        return user is null ? null : (user.Role, user.Username, user.SecurityStamp, user.Id);
    }

    /// <summary>Cookie 校验读取角色与安全戳；账号被删除或禁用时返回 null。</summary>
    public (UserRole Role, string SecurityStamp, Guid UserId)? GetActiveSession(string username)
    {
        // session：保存session值。
        var session = _db.Users.AsNoTracking()
            .Where(u => u.Username == username && u.IsActive)
            .Select(u => new { u.Role, u.SecurityStamp, u.Id })
            .SingleOrDefault();
        return session is null ? null : (session.Role, session.SecurityStamp, session.Id);
    }

    /// <summary>按用户名升序返回账号的安全字段，不包含密码哈希或盐。</summary>
    public IEnumerable<UserDto> GetUsers()
    {
        return _db.Users.AsNoTracking()
            .OrderBy(u => u.Username)
            .Select(u => new UserDto(
                u.Id,
                u.Username,
                u.Role.ToName(),
                u.Role.DisplayName(),
                u.IsActive,
                u.CreatedAt));
    }

    /// <summary>创建账号；用户名全局唯一，密码至少 6 个字符，角色必须是受支持值。</summary>
    public UserDto CreateUser(CreateUserRequest request)
    {
        // username：保存username值。
        var username = NormalizeUsername(request.Username);
        // role：保存role值。
        var role = ParseRole(request.Role);
        // password：保存password值。
        var password = request.Password ?? string.Empty;
        EnsurePasswordLength(password, role);

        if (_db.Users.Any(u => u.Username == username))
        {
            throw new ConflictException($"用户「{username}」已存在。");
        }

        // user：保存user值。
        var user = new User
        {
            Username = username,
            Role = role,
            IsActive = request.IsActive,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        SetPassword(user, password);

        _db.Users.Add(user);
        _db.SaveChanges();

        return ToDto(user);
    }

    /// <summary>
    /// 部分更新账号：<c>null</c> 字段保持原值。拒绝修改自己的角色或禁用自己，
    /// 并保证至少保留一名启用的管理员。账号不存在时返回 <c>null</c>。
    /// </summary>
    public UserDto? UpdateUser(Guid id, UpdateUserRequest request, string currentUsername)
    {
        // transaction：保存transaction值。
        using var transaction = _db.Database.BeginTransaction();
        // user：保存user值。
        var user = _db.Users.SingleOrDefault(u => u.Id == id);
        if (user is null)
        {
            transaction.Rollback();
            return null;
        }

        // newRole：保存new Role值。
        var newRole = request.Role is null ? (UserRole?)null : ParseRole(request.Role);
        // isSelf：保存is Self值。
        var isSelf = string.Equals(user.Username, currentUsername, StringComparison.Ordinal);
        if (isSelf)
        {
            if (newRole is not null && newRole != user.Role)
            {
                throw new ConflictException("不能修改自己的角色。");
            }
            if (request.IsActive is false)
            {
                throw new ConflictException("不能禁用自己的账号。");
            }
        }

        // 禁用或降级管理员之前，确保数据库中仍至少有一名启用管理员。
        var losesAdmin = user.Role == UserRole.Admin &&
            user.IsActive &&
            ((newRole is not null && newRole != UserRole.Admin) || request.IsActive is false);
        if (losesAdmin &&
            !_db.Users.Any(u => u.Id != user.Id && u.Role == UserRole.Admin && u.IsActive))
        {
            throw new ConflictException("至少需要保留一名启用的管理员账号。");
        }

        // passwordChanged：保存password Changed值。
        var passwordChanged = !string.IsNullOrWhiteSpace(request.Password);
        // roleChanged：保存role Changed值。
        var roleChanged = newRole is { } requestedRole && requestedRole != user.Role;
        // deactivated：保存deactivated值。
        var deactivated = request.IsActive is false;
        if (passwordChanged)
        {
            // password：保存password值。
            var password = request.Password!;
            // 按变更后的角色校验：把普通账号提升为管理员时同样要求更长的密码。
            EnsurePasswordLength(password, newRole ?? user.Role);
            SetPassword(user, password);
        }

        if (newRole is not null)
        {
            user.Role = newRole.Value;
        }

        if (request.IsActive is not null)
        {
            user.IsActive = request.IsActive.Value;
        }

        user.UpdatedAt = DateTimeOffset.UtcNow;
        _db.SaveChanges();
        transaction.Commit();

        if (passwordChanged || roleChanged || deactivated)
        {
            // 账号被禁用、降权或改密后，立即断开已有的长连接，避免继续接收推送。
            _connections?.RevokeUser(user.Username);
        }

        return ToDto(user);
    }

    /// <summary>删除账号；拒绝删除自己或最后一名启用的管理员。账号不存在时返回 <c>false</c>。</summary>
    public bool DeleteUser(Guid id, string currentUsername)
    {
        // transaction：保存transaction值。
        using var transaction = _db.Database.BeginTransaction();
        // user：保存user值。
        var user = _db.Users.SingleOrDefault(u => u.Id == id);
        if (user is null)
        {
            transaction.Rollback();
            return false;
        }

        if (string.Equals(user.Username, currentUsername, StringComparison.Ordinal))
        {
            throw new ConflictException("不能删除自己的账号。");
        }

        if (user.Role == UserRole.Admin &&
            user.IsActive &&
            !_db.Users.Any(u => u.Id != user.Id && u.Role == UserRole.Admin && u.IsActive))
        {
            throw new ConflictException("至少需要保留一名启用的管理员账号。");
        }

        _db.Users.Remove(user);
        _db.SaveChanges();
        transaction.Commit();
        _connections?.RevokeUser(user.Username);
        return true;
    }

    /// <summary>当前用户修改密码：旧密码不正确或账号停用时返回 <c>false</c>，新密码需 6–128 个字符。</summary>
    public bool ChangePassword(string username, string? oldPassword, string? newPassword)
    {
        // password：保存password值。
        var password = newPassword ?? string.Empty;

        // user：保存user值。
        var user = _db.Users.SingleOrDefault(u => u.Username == username);
        if (user is null || !user.IsActive || !IsPasswordMatch(user, oldPassword))
        {
            return false;
        }

        EnsurePasswordLength(password, user.Role);

        // 修改密码即轮换安全戳，使此前签发的所有会话立即失效。
        SetPassword(user, password);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        _db.SaveChanges();
        _connections?.RevokeUser(username);
        return true;
    }

    /// <summary>本机维护流程重置现有启用管理员的密码；目标不是启用管理员时返回 <c>false</c>。</summary>
    public bool ResetAdminPassword(string username, string? newPassword)
    {
        // normalizedUsername：保存normalized Username值。
        var normalizedUsername = NormalizeUsername(username);
        // user：保存user值。
        var user = _db.Users.SingleOrDefault(account =>
            account.Username == normalizedUsername &&
            account.Role == UserRole.Admin &&
            account.IsActive);
        if (user is null)
        {
            return false;
        }

        // password：保存password值。
        var password = newPassword ?? string.Empty;
        EnsurePasswordLength(password, UserRole.Admin);
        SetPassword(user, password);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        _db.SaveChanges();
        _connections?.RevokeUser(user.Username);
        return true;
    }

    /// <summary>仅在数据库没有任何账号时创建初始管理员，后续启动不会覆盖已有密码。</summary>
    public void EnsureDefaultAdmin(string adminUsername, string adminPassword)
    {
        // 只在完全没有账号时创建初始管理员，不在后续启动时覆盖管理员改过的密码。
        if (string.IsNullOrWhiteSpace(adminUsername) || string.IsNullOrWhiteSpace(adminPassword))
        {
            return;
        }

        if (_db.Users.Any())
        {
            return;
        }

        if (adminPassword.Length is < Limits.MinAdminPasswordLength or > Limits.MaxPasswordLength)
        {
            throw new InvalidOperationException(
                $"默认管理员密码长度需在 {Limits.MinAdminPasswordLength}–{Limits.MaxPasswordLength} 个字符之间。");
        }

        // user：保存user值。
        var user = new User
        {
            Username = NormalizeUsername(adminUsername),
            Role = UserRole.Admin,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        SetPassword(user, adminPassword);
        _db.Users.Add(user);
        _db.SaveChanges();
    }

    // 只查询一次账号，并在账号不存在时同样执行 KDF，避免通过响应时间判断用户名是否存在。
    private User? FindActiveUser(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrEmpty(password) ||
            username.Trim().Length > Limits.MaxUsernameLength)
        {
            return null;
        }

        // user：保存user值。
        var user = _db.Users.AsNoTracking().SingleOrDefault(u => u.Username == username.Trim());
        return user is { IsActive: true } && IsPasswordMatch(user, password) ? user : null;
    }

    /// <summary>判断是否满足Is Password Match条件。</summary>
    private static bool IsPasswordMatch(User? user, string? password)
    {
        // 超长密码直接拒绝，避免无效凭据驱动代价高昂的 KDF。
        if (password is { Length: > Limits.MaxPasswordLength })
        {
            return false;
        }

        // 不存在用户时使用固定占位盐和哈希，仍执行相同的 KDF 与固定时间比较。
        var salt = user?.PasswordSalt ?? PlaceholderSalt;
        // expectedHash：保存expected Hash值。
        var expectedHash = user?.PasswordHash ?? PlaceholderHash;
        // candidate：待验证或选择的候选值。
        var candidate = HashPassword(password ?? string.Empty, salt);
        return CryptographicOperations.FixedTimeEquals(candidate, expectedHash);
    }

    /// <summary>执行Ensure Password Length的具体处理。</summary>
    private static void EnsurePasswordLength(string password, UserRole role)
    {
        // minimum：保存minimum值。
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

    /// <summary>判断是否满足Hash Password条件。</summary>
    private static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>设置Password。</summary>
    private static void SetPassword(User user, string password)
    {
        // salt：密码哈希使用的随机盐。
        var salt = RandomNumberGenerator.GetBytes(16);
        user.PasswordHash = HashPassword(password, salt);
        user.PasswordSalt = salt;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
    }

    /// <summary>执行To Dto的具体处理。</summary>
    private static UserDto ToDto(User user) =>
        new(
            user.Id,
            user.Username,
            user.Role.ToName(),
            user.Role.DisplayName(),
            user.IsActive,
            user.CreatedAt);

    /// <summary>规范化Username并更新对象状态。</summary>
    private static string NormalizeUsername(string? username)
    {
        // trimmed：保存trimmed值。
        var trimmed = username?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > Limits.MaxUsernameLength)
        {
            throw new ArgumentException($"用户名必填且不能超过 {Limits.MaxUsernameLength} 个字符。");
        }

        if (trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("用户名不能包含控制字符。");
        }

        // trimmed：保存trimmed值。
        return trimmed;
    }

    /// <summary>执行解析Role处理。</summary>
    private static UserRole ParseRole(string? name) =>
        UserRoleExtensions.TryFromName(name, out var role)
            ? role
            : throw new ArgumentException("请选择有效的用户角色。");
}

/// <summary>用户管理接口返回的安全字段，不包含密码哈希或盐。</summary>
public sealed record UserDto(
    Guid Id,
    string Username,
    string Role,
    string RoleDisplayName,
    bool IsActive,
    DateTimeOffset CreatedAt);
