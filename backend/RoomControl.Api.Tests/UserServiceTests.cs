using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证用户输入、管理员保留规则、密码精确性及登录账号列表行为。</summary>
public sealed class UserServiceTests
{
    [Fact]
    public async Task CreateUser_RejectsUnknownRoleAndBlankUsername()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();

        Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", "owner", true)));
        Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("   ", "secret123456", "viewer", true)));
    }

    [Fact]
    public async Task UpdateUser_PreventsDisablingTheLastActiveAdmin()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var admin = fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        var other = fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));

        var error = Assert.Throws<ConflictException>(
            () => fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest(null, null, false), other.Username));
        Assert.Contains("管理员", error.Message);

        fixture.Service.CreateUser(new CreateUserRequest("admin2", "secret123456", UserRoleExtensions.AdminName, true));
        var updated = fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest(null, null, false), other.Username);
        Assert.NotNull(updated);
        Assert.False(updated.IsActive);
    }

    [Fact]
    public async Task UpdateUser_PreservesPasswordCharactersExactly()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var user = fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));

        fixture.Service.UpdateUser(user.Id, new UpdateUserRequest(" spaced pw ", null, null), "admin");

        Assert.NotNull(fixture.Service.Authenticate("ops", " spaced pw "));
        Assert.Null(fixture.Service.Authenticate("ops", "spaced pw"));
        Assert.Null(fixture.Service.Authenticate("ops", "secret123456"));
    }

    [Fact]
    public async Task UpdateUser_AllowsChangingOwnPassword()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var admin = fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));

        var updated = fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest("new-secret-123", null, null), "admin");

        Assert.NotNull(updated);
        Assert.NotNull(fixture.Service.Authenticate("admin", "new-secret-123"));
        Assert.Null(fixture.Service.Authenticate("admin", "secret123456"));
    }

    [Fact]
    public async Task PasswordLength_IsCappedAt128Characters()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var maxPassword = new string('a', 128);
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

    [Fact]
    public async Task ChangePassword_RotatesSecurityStamp()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));
        var before = fixture.Service.GetActiveSession("ops");
        Assert.NotNull(before);
        Assert.False(string.IsNullOrEmpty(before.Value.SecurityStamp));

        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        var after = fixture.Service.GetActiveSession("ops");
        Assert.NotNull(after);
        Assert.NotEqual(before.Value.SecurityStamp, after.Value.SecurityStamp);
    }

    [Fact]
    public async Task UpdateUser_PasswordResetRotatesSecurityStamp()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var user = fixture.Service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, true));
        var before = fixture.Service.Authenticate("ops", "secret123456");
        Assert.NotNull(before);

        fixture.Service.UpdateUser(user.Id, new UpdateUserRequest("reset-password", null, null), "admin");

        var after = fixture.Service.Authenticate("ops", "reset-password");
        Assert.NotNull(after);
        Assert.NotEqual(before.Value.SecurityStamp, after.Value.SecurityStamp);
    }

    [Fact]
    public async Task ResetAdminPassword_OnlyResetsActiveAdminAndRotatesSecurityStamp()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        fixture.Service.CreateUser(new CreateUserRequest("operator", "operator1", UserRoleExtensions.OperatorName, true));
        var before = fixture.Service.Authenticate("admin", "secret123456");
        Assert.NotNull(before);

        Assert.True(fixture.Service.ResetAdminPassword("admin", "replacement-admin-password"));

        var after = fixture.Service.Authenticate("admin", "replacement-admin-password");
        Assert.NotNull(after);
        Assert.NotEqual(before.Value.SecurityStamp, after.Value.SecurityStamp);
        Assert.Null(fixture.Service.Authenticate("admin", "secret123456"));
        Assert.False(fixture.Service.ResetAdminPassword("operator", "replacement-admin-password"));
        Assert.False(fixture.Service.ResetAdminPassword("missing", "replacement-admin-password"));
    }

    [Fact]
    public async Task ResetAdminPassword_RejectsDisabledAdminAndInvalidPasswordLength()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var admin = fixture.Service.CreateUser(new CreateUserRequest("admin", "secret123456", UserRoleExtensions.AdminName, true));
        fixture.Service.CreateUser(new CreateUserRequest("admin2", "secret654321", UserRoleExtensions.AdminName, true));

        fixture.Service.UpdateUser(admin.Id, new UpdateUserRequest(null, null, false), "admin2");

        Assert.False(fixture.Service.ResetAdminPassword("admin", "replacement-admin-password"));
        Assert.Throws<ArgumentException>(() =>
            fixture.Service.ResetAdminPassword("admin2", "shortpass"));
    }

    [Theory]
    [InlineData(UserRoleExtensions.ViewerName)]
    [InlineData(UserRoleExtensions.OperatorName)]
    public async Task CreateUser_RejectsPasswordShorterThanEightForNonAdmin(string role)
    {
        await using var fixture = await UserServiceFixture.CreateAsync();

        var error = Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(new CreateUserRequest("short", "short12", role, true)));

        Assert.Contains("8 个字符", error.Message);
    }

    [Fact]
    public async Task CreateUser_RejectsPasswordShorterThanTwelveForAdmin()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();

        var error = Assert.Throws<ArgumentException>(
            () => fixture.Service.CreateUser(
                new CreateUserRequest("admin", "eleven-char", UserRoleExtensions.AdminName, true)));

        Assert.Contains("12 个字符", error.Message);
    }

    [Fact]
    public async Task UpdateUser_PromotingToAdminRequiresLongerPassword()
    {
        await using var fixture = await UserServiceFixture.CreateAsync();
        var user = fixture.Service.CreateUser(
            new CreateUserRequest("ops", "operator1", UserRoleExtensions.OperatorName, true));

        // 提升为管理员时，沿用原 9 位口令的重置请求应被拒绝。
        Assert.Throws<ArgumentException>(
            () => fixture.Service.UpdateUser(
                user.Id,
                new UpdateUserRequest("operator1", UserRoleExtensions.AdminName, null),
                "admin"));
    }

    private sealed class UserServiceFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private UserServiceFixture(SqliteConnection connection, UserService service)
        {
            _connection = connection;
            Service = service;
        }

        public UserService Service { get; }

        public static async Task<UserServiceFixture> CreateAsync()
        {
            // 固定打开内存连接，确保 EnsureCreated 创建的数据库在整个用例期间存活。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ControlDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new ControlDbContext(options);
            await db.Database.EnsureCreatedAsync();
            return new UserServiceFixture(connection, new UserService(db));
        }

        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }
}
