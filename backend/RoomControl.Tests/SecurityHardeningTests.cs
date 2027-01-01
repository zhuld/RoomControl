using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>覆盖摄像头网络地址策略、品牌 Logo 校验与账号登录租约的防绕过行为。</summary>
public sealed class SecurityHardeningTests
{
    /// <summary>验证超标量、回环、链路本地与 IPv4 映射地址会被拦截，私有摄像头网段仍可使用。</summary>
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.8.8.8", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("64:ff9b::a9fe:a9fe", true)]
    [InlineData("2002:7f00:1::1", true)]
    [InlineData("2001:0:4136:e378::1", true)]
    [InlineData("192.168.1.64", false)]
    [InlineData("10.0.0.10", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("fd00::10", false)]
    public void CameraNetworkPolicy_BlocksDangerousAddresses(string value, bool blocked)
    {
        Assert.Equal(blocked, CameraNetworkPolicy.IsBlocked(IPAddress.Parse(value)));
    }

    /// <summary>摄像头配置明确拒绝 localhost 主机名及其子域，避免以主机名绕过 IP 字面量检查。</summary>
    [Theory]
    [InlineData("rtsp://localhost:554/stream")]
    [InlineData("rtsp://camera.localhost:554/stream")]
    public void ApplyRtsp_RejectsLocalhostHostnames(string rtspUrl)
    {
        var room = new Room();

        Assert.Throws<ArgumentException>(() =>
            RoomCameraConfig.ApplyRtsp(room, rtspUrl, "admin", "pwd", TestSecrets.Protector, string.Empty));
    }

    /// <summary>验证 Logo 只接受文件头匹配的栅格图片 base64 Data URL，并拒绝 SVG 与伪造格式。</summary>
    [Theory]
    [InlineData("data:image/png;base64,iVBORw0KGgo=", true)]
    [InlineData("data:image/jpeg;base64,/9j/4A==", true)]
    [InlineData("data:image/gif;base64,R0lGODlh", true)]
    [InlineData("data:image/webp;base64,UklGRgAAAABXRUJQ", true)]
    [InlineData("data:image/svg+xml;base64,PHN2Zy8+", false)]
    [InlineData("data:image/png;base64,/9j/4A==", false)]
    [InlineData("data:image/png,not-base64", false)]
    [InlineData("http://example.com/logo.png", false)]
    public void NormalizeBranding_ValidatesLogoFormatAndSignature(string logo, bool accepted)
    {
        if (accepted)
        {
            var (_, _, normalized) = DefinitionValidation.NormalizeBranding("站点", "", logo);
            Assert.Equal(logo, normalized);
            return;
        }

        Assert.Throws<ArgumentException>(() =>
            DefinitionValidation.NormalizeBranding("站点", "", logo));
    }

    /// <summary>验证同一账号的并发登录尝试在租约释放前必须等待，避免并发请求同时绕过失败阈值。</summary>
    [Fact]
    public async Task TryBeginAttempt_SerializesSameAccountAttempts()
    {
        await using var fixture = await ThrottleFixture.CreateAsync();
        var throttle = fixture.CreateThrottle(TimeProvider.System);
        var first = await throttle.TryBeginAttemptAsync("alice");
        Assert.NotNull(first);
        try
        {
            var secondTask = throttle.TryBeginAttemptAsync("alice");
            var completed = await Task.WhenAny(secondTask, Task.Delay(100));
            Assert.NotSame(secondTask, completed);

            first!.Dispose();
            using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(second);
        }
        finally
        {
            first!.Dispose();
        }
    }

    /// <summary>录像中转令牌绑定教室，换教室或篡改令牌均无法通过校验。</summary>
    [Fact]
    public void RelayToken_BindsToRoomAndRejectsTamperedTokens()
    {
        var store = new MediaMtxRelayTokenStore(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        var roomId = Guid.NewGuid();
        var token = store.Issue(roomId);

        Assert.True(store.Validate(roomId, token));
        Assert.False(store.Validate(Guid.NewGuid(), token));
        Assert.False(store.Validate(roomId, token + "x"));
        Assert.False(store.Validate(roomId, null));
        Assert.False(store.Validate(roomId, string.Empty));
    }

    /// <summary>WHEP 会话只能由创建者关闭，其他用户拿到会话 Id 也无法关闭或删除映射。</summary>
    [Fact]
    public void WhepSession_CanOnlyBeTakenByOwner()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new CameraWhepSessionStore(time);
        var roomId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var sessionId = store.TryIssue(roomId, ownerId, new Uri("http://127.0.0.1:8889/session"), out _);
        Assert.NotNull(sessionId);

        Assert.False(store.TryTake(roomId, otherId, isAdmin: false, sessionId!, out _));
        Assert.True(store.TryTake(roomId, ownerId, isAdmin: false, sessionId!, out var upstream));
        Assert.Equal(new Uri("http://127.0.0.1:8889/session"), upstream);
        Assert.False(store.TryTake(roomId, ownerId, isAdmin: false, sessionId!, out _));
    }

    /// <summary>播放令牌按配置的有效期过期，并且不能跨教室复用。</summary>
    [Fact]
    public void PlaybackToken_ExpiresAfterConfiguredLifetimeAndRejectsOtherRooms()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MediaMtx:PlaybackTokenLifetimeMinutes"] = "10"
            })
            .Build();
        var store = new MediaMtxPlaybackTokenStore(time, configuration);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var token = store.Issue(roomId, userId, "stamp");

        Assert.True(store.TryGetGrant(token, roomId, out var grantUserId, out var stamp));
        Assert.Equal(userId, grantUserId);
        Assert.Equal("stamp", stamp);
        Assert.False(store.TryGetGrant(token, Guid.NewGuid(), out _, out _));

        time.Advance(TimeSpan.FromMinutes(9));
        Assert.True(store.TryGetGrant(token, roomId, out _, out _));
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(store.TryGetGrant(token, roomId, out _, out _));
    }

    /// <summary>用于测试的独立内存 SQLite 数据库与上下文工厂。</summary>
    private sealed class ThrottleFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private ThrottleFixture(
            SqliteConnection connection,
            ServiceProvider services,
            IDbContextFactory<ControlDbContext> factory)
        {
            _connection = connection;
            _services = services;
            Factory = factory;
        }

        public IDbContextFactory<ControlDbContext> Factory { get; }

        public LoginThrottle CreateThrottle(TimeProvider time) => new(Factory, time);

        public static async Task<ThrottleFixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connection));
            var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
            }

            return new ThrottleFixture(connection, provider, factory);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>测试用可推进时钟，用于验证令牌过期而不等待真实时间。</summary>
    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
