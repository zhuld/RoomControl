using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>负责用户认证、密码哈希、角色维护和账号生命周期校验。</summary>
/// <remarks>密码使用 PBKDF2-HMAC-SHA256 与每账号随机盐存储；每次设置密码都会轮换安全戳以作废旧 Cookie 会话。</remarks>
public sealed class UserService
{
    /// <summary>认证 Cookie 中的安全戳声明；密码变更后与服务端不一致即拒绝旧会话。</summary>
    public const string SecurityStampClaimType = "security_stamp";
    /// <summary>认证 Cookie 中的会话签发时间声明（Unix 秒），用于强制绝对会话寿命上限。</summary>
    public const string SessionIssuedClaimType = "session_issued";

    /// <summary>PBKDF2-HMAC-SHA256 迭代次数；与 16 字节随机盐、32 字节输出配合。</summary>
    private const int Iterations = 210_000;
    // 固定占位盐与哈希：不存在用户时仍执行相同 KDF，且每次进程重启值不变，
    // 避免因盐不同导致的任何可测时序差异。
    /// <summary>固定 16 字节占位盐，用于账号不存在时执行与真实账号相同的 KDF。</summary>
    private static readonly byte[] PlaceholderSalt = new byte[16];
    /// <summary>固定 32 字节占位哈希，与占位盐配合维持等时校验路径。</summary>
    private static readonly byte[] PlaceholderHash = new byte[32];
    /// <summary>请求范围内的主数据库上下文。</summary>
    private readonly ControlDbContext _db;
    /// <summary>可选实时连接登记表；账号被禁用、降权、删除或改密后用于立即断开旧连接。</summary>
    private readonly RealtimeConnectionRegistry? _connections;

    /// <summary>创建用户服务；可选注入实时连接登记表以在账号变更时断开连接。</summary>
    /// <param name="db">主数据库上下文。</param>
    /// <param name="connections">实时连接登记表，可为空。</param>
    public UserService(ControlDbContext db, RealtimeConnectionRegistry? connections = null)
    {
        _db = db;
        _connections = connections;
    }

    /// <summary>校验凭据；成功返回当前角色与规范化用户名，失败或账号停用返回 <c>null</c>。</summary>
    /// <param name="username">登录用户名。</param>
    /// <param name="password">明文密码。</param>
    /// <returns>认证成功时的角色、用户名、安全戳与用户 ID；失败时为 null。</returns>
    public (UserRole Role, string Username, string SecurityStamp, Guid UserId)? Authenticate(string? username, string? password)
    {
        // 查询活动账号并执行密码校验；不存在时内部走占位 KDF 路径。
        var user = FindActiveUser(username, password);
        return user is null ? null : (user.Role, user.Username, user.SecurityStamp, user.Id);
    }

    /// <summary>Cookie 校验读取角色与安全戳；账号被删除或禁用时返回 null。</summary>
    /// <param name="username">要查询的规范化用户名。</param>
    /// <returns>活动账号的角色、安全戳与用户 ID；不存在或停用时为 null。</returns>
    public (UserRole Role, string SecurityStamp, Guid UserId)? GetActiveSession(string username)
    {
        // 仅投影角色、安全戳和 Id，并由调用方比对 Cookie 中的安全戳。
        var session = _db.Users.AsNoTracking()
            .Where(u => u.Username == username && u.IsActive)
            .Select(u => new { u.Role, u.SecurityStamp, u.Id })
            .SingleOrDefault();
        return session is null ? null : (session.Role, session.SecurityStamp, session.Id);
    }

    /// <summary>按用户名升序返回账号的安全字段，不包含密码哈希或盐。</summary>
    /// <returns>用户安全字段投影序列。</returns>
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

    /// <summary>创建账号；用户名全局唯一，密码长度按角色校验，角色必须是受支持值。</summary>
    /// <param name="request">创建用户请求。</param>
    /// <returns>新账号的安全字段 DTO。</returns>
    /// <exception cref="ArgumentException">用户名、角色或密码不合法时抛出。</exception>
    /// <exception cref="ConflictException">用户名已存在时抛出。</exception>
    public UserDto CreateUser(CreateUserRequest request)
    {
        // 规范化用户名；解析并校验角色名称。
        var username = NormalizeUsername(request.Username);
        var role = ParseRole(request.Role);
        // 密码为空按空串处理，由长度规则统一拒绝。
        var password = request.Password ?? string.Empty;
        EnsurePasswordLength(password, role);

        // 用户名全局唯一，重复时返回 409 对应的 ConflictException。
        if (_db.Users.Any(u => u.Username == username))
        {
            throw new ConflictException($"用户「{username}」已存在。");
        }

        // 初始化新账号并写入带随机盐的密码哈希与新安全戳。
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
    /// <param name="id">目标用户 ID。</param>
    /// <param name="request">部分更新请求。</param>
    /// <param name="currentUsername">当前操作人的用户名，用于自修改保护。</param>
    /// <returns>更新后的用户 DTO；账号不存在时为 null。</returns>
    /// <exception cref="ArgumentException">角色或新密码不合法时抛出。</exception>
    /// <exception cref="ConflictException">违反自修改、最后管理员或用户名冲突规则时抛出。</exception>
    public UserDto? UpdateUser(Guid id, UpdateUserRequest request, string currentUsername)
    {
        // “至少保留一名启用管理员”的检查与更新写入放在同一事务中，避免并发操作绕过约束。
        using var transaction = _db.Database.BeginTransaction();
        var user = _db.Users.SingleOrDefault(u => u.Id == id);
        if (user is null)
        {
            transaction.Rollback();
            return null;
        }

        // 角色为空表示不修改；非法角色在修改前即抛出。
        var newRole = request.Role is null ? (UserRole?)null : ParseRole(request.Role);
        // 禁止修改自己的角色或禁用自己，防止当前会话自锁。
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

        // 判断本次更新是否会让一名启用管理员降级或被禁用。
        var losesAdmin = user.Role == UserRole.Admin &&
            user.IsActive &&
            ((newRole is not null && newRole != UserRole.Admin) || request.IsActive is false);
        if (losesAdmin &&
            !_db.Users.Any(u => u.Id != user.Id && u.Role == UserRole.Admin && u.IsActive))
        {
            // 若不存在其他启用管理员则拒绝，保证任一时刻至少有一名管理员可用。
            throw new ConflictException("至少需要保留一名启用的管理员账号。");
        }

        // 仅在密码、角色或禁用状态变化时需要在提交后吊销实时连接。
        var passwordChanged = !string.IsNullOrWhiteSpace(request.Password);
        var roleChanged = newRole is { } requestedRole && requestedRole != user.Role;
        var deactivated = request.IsActive is false;
        if (passwordChanged)
        {
            var password = request.Password!;
            // 按变更后的角色校验：把普通账号提升为管理员时同样要求更长的密码。
            EnsurePasswordLength(password, newRole ?? user.Role);
            // 重算哈希并轮换安全戳，使旧 Cookie 会话立即失效；同时清除登录锁定，便于管理员解锁账号。
            SetPassword(user, password);
            _db.LoginAttempts.RemoveRange(_db.LoginAttempts.Where(attempt => attempt.Username == user.Username));
        }

        // 应用角色与启用状态的部分更新。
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
            // 事务提交后再吊销长连接，避免回滚时误断在线用户；账号降权/禁用/改密都会触发。
            _connections?.RevokeUser(user.Username);
        }

        return ToDto(user);
    }

    /// <summary>删除账号；拒绝删除自己或最后一名启用的管理员。账号不存在时返回 <c>false</c>。</summary>
    /// <param name="id">目标用户 ID。</param>
    /// <param name="currentUsername">当前操作人的用户名。</param>
    /// <returns>删除成功时返回 true；账号不存在时返回 false。</returns>
    /// <exception cref="ConflictException">删除自己或最后一名启用管理员时抛出。</exception>
    public bool DeleteUser(Guid id, string currentUsername)
    {
        // 最后管理员检查与删除写入处于同一事务，避免并发删除绕过约束。
        using var transaction = _db.Database.BeginTransaction();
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
        // 删除提交后立即断开该账号的活动连接。
        _connections?.RevokeUser(user.Username);
        return true;
    }

    /// <summary>当前用户修改密码：旧密码不正确或账号停用时返回 <c>false</c>，新密码需满足角色长度规则。</summary>
    /// <param name="username">用户名。</param>
    /// <param name="oldPassword">旧密码。</param>
    /// <param name="newPassword">新密码。</param>
    /// <returns>密码修改成功时返回 true。</returns>
    /// <exception cref="ArgumentException">新密码长度不符合当前角色规则时抛出。</exception>
    public bool ChangePassword(string username, string? oldPassword, string? newPassword)
    {
        // 新密码为空将因长度不足被拒绝。
        var password = newPassword ?? string.Empty;

        // 账号不存在、已停用或旧密码不匹配时统一返回 false，不泄露具体原因。
        var user = _db.Users.SingleOrDefault(u => u.Username == username);
        if (user is null || !user.IsActive || !IsPasswordMatch(user, oldPassword))
        {
            return false;
        }

        EnsurePasswordLength(password, user.Role);

        // 修改密码即轮换安全戳，使此前签发的所有 Cookie 会话立即失效，并清除失败的登录锁定记录。
        SetPassword(user, password);
        _db.LoginAttempts.RemoveRange(_db.LoginAttempts.Where(attempt => attempt.Username == user.Username));
        user.UpdatedAt = DateTimeOffset.UtcNow;
        _db.SaveChanges();
        // 同步断开该用户所有实时连接。
        _connections?.RevokeUser(username);
        return true;
    }

    /// <summary>注销指定账号的全部会话：轮换安全戳并断开其 SignalR 连接。</summary>
    /// <param name="username">要注销会话的账号名。</param>
    /// <returns>账号存在并完成注销时返回 true。</returns>
    public bool RevokeSessions(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        var user = _db.Users.SingleOrDefault(account => account.Username == username);
        if (user is null)
        {
            return false;
        }

        user.SecurityStamp = NewSecurityStamp();
        user.UpdatedAt = DateTimeOffset.UtcNow;
        _db.SaveChanges();
        _connections?.RevokeUser(user.Username);
        return true;
    }

    /// <summary>本机维护流程重置现有启用管理员的密码；目标不是启用管理员时返回 <c>false</c>。</summary>
    /// <param name="username">管理员用户名。</param>
    /// <param name="newPassword">新密码，需满足管理员长度规则。</param>
    /// <returns>重置成功时返回 true；账号不存在或不是启用管理员时返回 false。</returns>
    /// <exception cref="ArgumentException">用户名或新密码不合法时抛出。</exception>
    public bool ResetAdminPassword(string username, string? newPassword)
    {
        // 规范化用户名并仅匹配存在且启用的管理员账号。
        var normalizedUsername = NormalizeUsername(username);
        var user = _db.Users.SingleOrDefault(account =>
            account.Username == normalizedUsername &&
            account.Role == UserRole.Admin &&
            account.IsActive);
        if (user is null)
        {
            return false;
        }

        // 维护重置同样应用管理员密码长度规则。
        var password = newPassword ?? string.Empty;
        EnsurePasswordLength(password, UserRole.Admin);
        SetPassword(user, password);
        // 本地维护重置密码时一并清除该账号的登录锁定，避免因锁定记录继续拒绝恢复后的登录。
        _db.LoginAttempts.RemoveRange(_db.LoginAttempts.Where(attempt => attempt.Username == user.Username));
        user.UpdatedAt = DateTimeOffset.UtcNow;
        _db.SaveChanges();
        // 轮换安全戳后立即断开旧会话连接。
        _connections?.RevokeUser(user.Username);
        return true;
    }

    /// <summary>仅在数据库没有任何账号时创建初始管理员，后续启动不会覆盖已有密码。</summary>
    /// <param name="adminUsername">初始管理员用户名。</param>
    /// <param name="adminPassword">初始管理员密码，需符合管理员长度要求。</param>
    /// <exception cref="InvalidOperationException">初始管理员密码长度超出允许范围时抛出。</exception>
    public void EnsureDefaultAdmin(string adminUsername, string adminPassword)
    {
        // 未提供管理员用户名/密码或数据库中已有任意账号时跳过初始化。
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

        // 新建启用的管理员并写入密码哈希与安全戳。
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

    /// <summary>查询活动账号并校验密码；账号不存在时同样执行占位 KDF，降低通过响应时间枚举用户名的风险。</summary>
    private User? FindActiveUser(string? username, string? password)
    {
        // 空用户名/空密码或超长用户名直接拒绝，避免无效查询与 KDF。
        if (string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrEmpty(password) ||
            username.Trim().Length > Limits.MaxUsernameLength)
        {
            return null;
        }

        // 只查询一次账号；无论账号不存在还是已禁用，都执行相同次数的 KDF 与固定时间比较，避免时序枚举。
        var user = _db.Users.AsNoTracking().SingleOrDefault(u => u.Username == username.Trim());
        var passwordMatches = IsPasswordMatch(user, password);
        return user is { IsActive: true } && passwordMatches ? user : null;
    }

    /// <summary>校验密码是否与账号哈希匹配；不存在用户时也执行固定占位哈希与固定时间比较。</summary>
    private static bool IsPasswordMatch(User? user, string? password)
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
    private static void EnsurePasswordLength(string password, UserRole role)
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

    /// <summary>使用 PBKDF2-HMAC-SHA256、固定迭代次数和指定盐派生 32 字节密码哈希。</summary>
    private static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>为账号生成新随机盐、重算密码哈希并轮换安全戳。</summary>
    /// <remarks>调用方在提交账号变更后需吊销该用户的实时连接，使旧会话立即失效。</remarks>
    private static void SetPassword(User user, string password)
    {
        // 每次设置密码都生成新的 16 字节随机盐。
        var salt = RandomNumberGenerator.GetBytes(16);
        // 写入哈希、盐并轮换安全戳，使旧会话失效。
        user.PasswordHash = HashPassword(password, salt);
        user.PasswordSalt = salt;
        user.SecurityStamp = NewSecurityStamp();
    }

    /// <summary>生成新的会话安全戳，用于密码变更或退出登录后吊销既有 Cookie。</summary>
    private static string NewSecurityStamp() => Guid.NewGuid().ToString("N");

    /// <summary>将用户实体映射为不含密码字段的接口响应。</summary>
    private static UserDto ToDto(User user) =>
        new(
            user.Id,
            user.Username,
            user.Role.ToName(),
            user.Role.DisplayName(),
            user.IsActive,
            user.CreatedAt);

    /// <summary>规范化用户名：去除首尾空白，校验非空、长度上限且不含控制字符。</summary>
    private static string NormalizeUsername(string? username)
    {
        var trimmed = username?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > Limits.MaxUsernameLength)
        {
            throw new ArgumentException($"用户名必填且不能超过 {Limits.MaxUsernameLength} 个字符。");
        }

        if (trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("用户名不能包含控制字符。");
        }

        // 返回规范化后的用户名。
        return trimmed;
    }

    /// <summary>解析角色名称；无效值抛出 <see cref="ArgumentException"/>。</summary>
    private static UserRole ParseRole(string? name) =>
        UserRoleExtensions.TryFromName(name, out var role)
            ? role
            : throw new ArgumentException("请选择有效的用户角色。");
}

/// <summary>用户管理接口返回的安全字段，不包含密码哈希或盐。</summary>
/// <param name="Id">用户主键。</param>
/// <param name="Username">登录用户名。</param>
/// <param name="Role">角色内部名称。</param>
/// <param name="RoleDisplayName">角色界面显示名。</param>
/// <param name="IsActive">账号是否启用。</param>
/// <param name="CreatedAt">账号创建时间（UTC）。</param>
public sealed record UserDto(
    Guid Id,
    string Username,
    string Role,
    string RoleDisplayName,
    bool IsActive,
    DateTimeOffset CreatedAt);
