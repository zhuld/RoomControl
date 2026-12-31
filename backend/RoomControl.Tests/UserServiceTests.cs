using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证用户输入、管理员保留规则、密码精确性及登录账号列表行为。</summary>
public sealed class UserServiceTests
{
    /// <summary>创建User_Rejects Unknown Role And Blank Username。</summary>
    [Fact]
    public async Task CreateUser_RejectsUnknownRoleAndBlankUsername()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();

        Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", "owner", true)));
        Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("   ", "secret123456", "viewer", true)));
    }

    /// <summary>更新User_Prevents Disabling The Last Active Admin。</summary>
    [Fact]
    public async Task UpdateUser_PreventsDisablingTheLastActiveAdmin()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // admin：保存admin值。
        var admin = fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        // other：保存other值。
        var other = fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<ConflictException>(
            () => fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest(null, null, false), other.Username));
        Assert.Contains("管理员", error.Message);

        fixture.Service.CreateUser(new CreateUserRequest("admin2", "secret123456", UserRoleExtensions.AdminName, true));
        // updated：保存updated值。
        var updated = fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest(null, null, false), other.Username);
        Assert.NotNull(updated);
        Assert.False(updated.IsActive);
    }

    /// <summary>更新User_Preserves Password Characters Exactly。</summary>
    [Fact]
    public async Task UpdateUser_PreservesPasswordCharactersExactly()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // user：保存user值。
        var user = fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));

        fixture.Service.UpdateUser(user.Id, new UpdateUserRequest(" spaced pw ", null, null), "admin");

        Assert.NotNull(fixture.Service.Authenticate("ops", " spaced pw "));
        Assert.Null(fixture.Service.Authenticate("ops", "spaced pw"));
        Assert.Null(fixture.Service.Authenticate("ops", "secret123456"));
    }

    /// <summary>更新User_Allows Changing Own Password。</summary>
    [Fact]
    public async Task UpdateUser_AllowsChangingOwnPassword()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // admin：保存admin值。
        var admin = fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));

        // updated：保存updated值。
        var updated = fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest("new-secret-123", null, null), "admin");

        Assert.NotNull(updated);
        Assert.NotNull(fixture.Service.Authenticate("admin", "new-secret-123"));
        Assert.Null(fixture.Service.Authenticate("admin", "secret123456"));
    }

    /// <summary>执行Password Length_Is Capped At128 Characters的具体处理。</summary>
    [Fact]
    public async Task PasswordLength_IsCappedAt128Characters()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // maxPassword：保存max Password值。
        var maxPassword = new string('a', 128);
        // overlong：保存overlong值。
        var overlong = new string('a', 129);

        Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("ops", overlong, UserRoleExtensions.OperatorName, true)));

        fixture.Service.CreateUser(new CreateUserRequest("ops", maxPassword, UserRoleExtensions.OperatorName, true));
        Assert.NotNull(fixture.Service.Authenticate("ops", maxPassword));

        // 登录与修改密码都拒绝超长输入，避免无效凭据触发代价高昂的 KDF。
        Assert.Null(fixture.Service.Authenticate("ops", overlong));
        Assert.Throws<ArgumentException>(() => fixture.Service.ChangePassword("ops", maxPassword, overlong));
        Assert.NotNull(fixture.Service.Authenticate("ops", maxPassword));
    }

    /// <summary>执行Change Password_Rotates Security Stamp的具体处理。</summary>
    [Fact]
    public async Task ChangePassword_RotatesSecurityStamp()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));
        // before：保存before值。
        var before = fixture.Service.GetActiveSession("ops");
        Assert.NotNull(before);
        Assert.False(string.IsNullOrEmpty(before.Value.SecurityStamp));

        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        // after：保存after值。
        var after = fixture.Service.GetActiveSession("ops");
        Assert.NotNull(after);
        Assert.NotEqual(before.Value.SecurityStamp, after.Value.SecurityStamp);
    }

    /// <summary>更新User_Password Reset Rotates Security Stamp。</summary>
    [Fact]
    public async Task UpdateUser_PasswordResetRotatesSecurityStamp()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // user：保存user值。
        var user = fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));
        // before：保存before值。
        var before = fixture.Service.Authenticate("ops", "secret123456");
        Assert.NotNull(before);

        fixture.Service.UpdateUser(user.Id, new UpdateUserRequest("reset-password", null, null), "admin");

        // after：保存after值。
        var after = fixture.Service.Authenticate("ops", "reset-password");
        Assert.NotNull(after);
        Assert.NotEqual(before.Value.SecurityStamp, after.Value.SecurityStamp);
    }

    /// <summary>执行Reset Admin Password_Only Resets Active Admin And Rotates Security Stamp的具体处理。</summary>
    [Fact]
    public async Task ResetAdminPassword_OnlyResetsActiveAdminAndRotatesSecurityStamp()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        fixture.Service.CreateUser(new CreateUserRequest("operator", "operator1", UserRoleExtensions.OperatorName, true));
        // before：保存before值。
        var before = fixture.Service.Authenticate("admin", "secret123456");
        Assert.NotNull(before);

        Assert.True(fixture.Service.ResetAdminPassword("admin", "replacement-admin-password"));

        // after：保存after值。
        var after = fixture.Service.Authenticate("admin", "replacement-admin-password");
        Assert.NotNull(after);
        Assert.NotEqual(before.Value.SecurityStamp, after.Value.SecurityStamp);
        Assert.Null(fixture.Service.Authenticate("admin", "secret123456"));
        Assert.False(fixture.Service.ResetAdminPassword("operator", "replacement-admin-password"));
        Assert.False(fixture.Service.ResetAdminPassword("missing", "replacement-admin-password"));
    }

    /// <summary>执行Reset Admin Password_Rejects Disabled Admin And Invalid Password Length的具体处理。</summary>
    [Fact]
    public async Task ResetAdminPassword_RejectsDisabledAdminAndInvalidPasswordLength()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // admin：保存admin值。
        var admin = fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        fixture.Service.CreateUser(new CreateUserRequest("admin2", "secret654321", UserRoleExtensions.AdminName, true));

        fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest(null, null, false), "admin2");

        Assert.False(fixture.Service.ResetAdminPassword("admin", "replacement-admin-password"));
        Assert.Throws<ArgumentException>(() =>
            fixture.Service.ResetAdminPassword("admin2", "shortpass"));
    }

    [Theory]
    /// <summary>创建User_Rejects Password Shorter Than Eight For Non Admin。</summary>
    [InlineData(UserRoleExtensions.ViewerName)]
    /// <summary>创建User_Rejects Password Shorter Than Eight For Non Admin。</summary>
    [InlineData(UserRoleExtensions.OperatorName)]
    public async Task CreateUser_RejectsPasswordShorterThanEightForNonAdmin(string role)
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("short", "short12", role, true)));

        Assert.Contains("8 个字符", error.Message);
    }

    /// <summary>创建User_Rejects Password Shorter Than Twelve For Admin。</summary>
    [Fact]
    public async Task CreateUser_RejectsPasswordShorterThanTwelveForAdmin()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();

        // error：本次捕获或需报告的错误。
        var error = Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(
                new CreateUserRequest("admin", "eleven-char", UserRoleExtensions.AdminName, true)));

        Assert.Contains("12 个字符", error.Message);
    }

    /// <summary>更新User_Promoting To Admin Requires Longer Password。</summary>
    [Fact]
    public async Task UpdateUser_PromotingToAdminRequiresLongerPassword()
    {
        // fixture：保存fixture值。
        await using var fixture = await UserServiceFixture.CreateAsync();
        // user：保存user值。
        var user = fixture.Service.CreateUser(
            new CreateUserRequest("ops", "operator1", UserRoleExtensions.OperatorName, true));

        // 提升为管理员时，沿用原 9 位口令的重置请求应被拒绝。
        Assert.Throws<ArgumentException>(
            () => fixture.Service.UpdateUser(
                user.Id,
                new UpdateUserRequest("operator1", UserRoleExtensions.AdminName, null),
                "admin"));
    }

    /// <summary>重置管理员密码会清除登录锁定记录，使被恶意锁定的管理员可立即恢复登录。</summary>
    [Fact]
    public async Task ResetAdminPassword_ClearsLoginLockout()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        fixture.Db.LoginAttempts.Add(new LoginAttempt
        {
            Username = "admin",
            FailureCount = 0,
            LastFailureAtUtc = DateTimeOffset.UtcNow,
            LockedUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();

        Assert.True(fixture.Service.ResetAdminPassword("admin", "replacement-admin-password"));

        Assert.False(fixture.Db.LoginAttempts.Any(item => item.Username == "admin"));
    }

    /// <summary>表示User Service Fixture相关的数据和职责。</summary>
    private sealed class UserServiceFixture : IAsyncDisposable
    {
        /// <summary>保存所属实例的connection状态。</summary>
        private readonly SqliteConnection _connection;

        /// <summary>在请求管道中启用r Service Fixture。</summary>
        private UserServiceFixture(SqliteConnection connection, UserService service, ControlDbContext db)
        {
            _connection = connection;
            Service = service;
            Db = db;
        }

        /// <summary>获取或设置Service的当前值。</summary>
        public UserService Service { get; }
        /// <summary>获取测试共享的数据库上下文。</summary>
        public ControlDbContext Db { get; }

        /// <summary>创建Create。</summary>
        public static async Task<UserServiceFixture> CreateAsync()
        {
            // 固定打开内存连接，确保 EnsureCreated 创建的数据库在整个用例期间存活。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            // options：新创建的 方法或连接使用的配置选项。
            var options = new DbContextOptionsBuilder<ControlDbContext>()
                .UseSqlite(connection)
                .Options;
            // db：新创建的 数据库上下文或当前数据库操作句柄。
            var db = new ControlDbContext(options);
            await db.Database.EnsureCreatedAsync();
            return new UserServiceFixture(connection, new UserService(db), db);
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }
}
