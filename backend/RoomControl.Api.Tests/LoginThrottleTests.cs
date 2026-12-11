using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>使用可控时钟与 SQLite 验证失败阈值、锁定时长、过期计数与重启持久化。</summary>
public sealed class LoginThrottleTests
{
    [Fact]
    public async Task RecordFailure_BlocksOnlyAfterThresholdAndClearsOnSuccess()
    {
        await using var fixture = await ThrottleFixture.CreateAsync();
        var time = new FakeTimeProvider();
        var throttle = fixture.CreateThrottle(time);

        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }
        Assert.False(await throttle.IsBlockedAsync("alice"));

        await throttle.ResetAsync("alice");
        await throttle.RecordFailureAsync("alice");
        Assert.False(await throttle.IsBlockedAsync("alice"));

        for (var i = 1; i < LoginThrottle.MaxFailures; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }
        Assert.True(await throttle.IsBlockedAsync("alice"));
        Assert.False(await throttle.IsBlockedAsync("bob"));
    }

    [Fact]
    public async Task IsBlocked_ReleasesAfterLockoutDuration()
    {
        await using var fixture = await ThrottleFixture.CreateAsync();
        var time = new FakeTimeProvider();
        var throttle = fixture.CreateThrottle(time);
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }
        Assert.True(await throttle.IsBlockedAsync("alice"));

        time.Advance(TimeSpan.FromMinutes(4));
        Assert.True(await throttle.IsBlockedAsync("alice"));

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await throttle.IsBlockedAsync("alice"));
    }

    [Fact]
    public async Task RecordFailure_ForgetsStaleFailures()
    {
        await using var fixture = await ThrottleFixture.CreateAsync();
        var time = new FakeTimeProvider();
        var throttle = fixture.CreateThrottle(time);
        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }

        time.Advance(TimeSpan.FromMinutes(20));
        await throttle.RecordFailureAsync("alice");

        Assert.False(await throttle.IsBlockedAsync("alice"));
    }

    [Fact]
    public async Task Lockout_SurvivesServiceRestart()
    {
        await using var fixture = await ThrottleFixture.CreateAsync();
        var time = new FakeTimeProvider();
        var first = fixture.CreateThrottle(time);
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
        {
            await first.RecordFailureAsync("alice");
        }

        // 模拟进程重启：新的服务实例共享同一数据库。
        var restarted = fixture.CreateThrottle(time);

        Assert.True(await restarted.IsBlockedAsync("alice"));
    }

    private sealed class ThrottleFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private ThrottleFixture(SqliteConnection connection, ServiceProvider services, IDbContextFactory<ControlDbContext> factory)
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

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        // 测试推进时间而不等待真实锁定窗口。
        public void Advance(TimeSpan delta) => _now += delta;
    }
}