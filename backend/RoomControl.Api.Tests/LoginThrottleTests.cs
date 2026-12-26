using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>使用可控时钟与 SQLite 验证失败阈值、锁定时长、过期计数与重启持久化。</summary>
public sealed class LoginThrottleTests
{
    /// <summary>执行Record Failure_Blocks Only After Threshold And Clears On Success的具体处理。</summary>
    [Fact]
    public async Task RecordFailure_BlocksOnlyAfterThresholdAndClearsOnSuccess()
    {
        // fixture：保存fixture值。
        await using var fixture = await ThrottleFixture.CreateAsync();
        // time：保存time值。
        var time = new FakeTimeProvider();
        // throttle：保存throttle值。
        var throttle = fixture.CreateThrottle(time);

        // i：循环使用的局部状态或迭代变量。
        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }
        Assert.False(await throttle.IsBlockedAsync("alice"));

        await throttle.ResetAsync("alice");
        await throttle.RecordFailureAsync("alice");
        Assert.False(await throttle.IsBlockedAsync("alice"));

        // i：循环使用的局部状态或迭代变量。
        for (var i = 1; i < LoginThrottle.MaxFailures; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }
        Assert.True(await throttle.IsBlockedAsync("alice"));
        Assert.False(await throttle.IsBlockedAsync("bob"));
    }

    /// <summary>判断是否满足Is Blocked_Releases After Lockout Duration条件。</summary>
    [Fact]
    public async Task IsBlocked_ReleasesAfterLockoutDuration()
    {
        // fixture：保存fixture值。
        await using var fixture = await ThrottleFixture.CreateAsync();
        // time：保存time值。
        var time = new FakeTimeProvider();
        // throttle：保存throttle值。
        var throttle = fixture.CreateThrottle(time);
        // i：循环使用的局部状态或迭代变量。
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

    /// <summary>执行Record Failure_Forgets Stale Failures的具体处理。</summary>
    [Fact]
    public async Task RecordFailure_ForgetsStaleFailures()
    {
        // fixture：保存fixture值。
        await using var fixture = await ThrottleFixture.CreateAsync();
        // time：保存time值。
        var time = new FakeTimeProvider();
        // throttle：保存throttle值。
        var throttle = fixture.CreateThrottle(time);
        // i：循环使用的局部状态或迭代变量。
        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++)
        {
            await throttle.RecordFailureAsync("alice");
        }

        time.Advance(TimeSpan.FromMinutes(20));
        await throttle.RecordFailureAsync("alice");

        Assert.False(await throttle.IsBlockedAsync("alice"));
    }

    /// <summary>执行Lockout_Survives Service Restart的具体处理。</summary>
    [Fact]
    public async Task Lockout_SurvivesServiceRestart()
    {
        // fixture：保存fixture值。
        await using var fixture = await ThrottleFixture.CreateAsync();
        // time：保存time值。
        var time = new FakeTimeProvider();
        // first：保存first值。
        var first = fixture.CreateThrottle(time);
        // i：循环使用的局部状态或迭代变量。
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
        {
            await first.RecordFailureAsync("alice");
        }

        // 模拟进程重启：新的服务实例共享同一数据库。
        var restarted = fixture.CreateThrottle(time);

        Assert.True(await restarted.IsBlockedAsync("alice"));
    }

    /// <summary>表示Throttle Fixture相关的数据和职责。</summary>
    private sealed class ThrottleFixture : IAsyncDisposable
    {
        /// <summary>保存所属实例的connection状态。</summary>
        private readonly SqliteConnection _connection;
        /// <summary>保存所属实例的services状态。</summary>
        private readonly ServiceProvider _services;

        /// <summary>执行Throttle Fixture的具体处理。</summary>
        private ThrottleFixture(SqliteConnection connection, ServiceProvider services, IDbContextFactory<ControlDbContext> factory)
        {
            _connection = connection;
            _services = services;
            Factory = factory;
        }

        /// <summary>获取或设置Factory的当前值。</summary>
        public IDbContextFactory<ControlDbContext> Factory { get; }

        /// <summary>创建Throttle。</summary>
        public LoginThrottle CreateThrottle(TimeProvider time) => new(Factory, time);

        /// <summary>创建Create。</summary>
        public static async Task<ThrottleFixture> CreateAsync()
        {
            // connection：新创建的 已建立或待关闭的连接。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            // services：保存services值。
            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connection));
            // provider：保存provider值。
            var provider = services.BuildServiceProvider();
            // factory：保存factory值。
            var factory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
            }

            return new ThrottleFixture(connection, provider, factory);
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>表示Fake Time Provider相关的数据和职责。</summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        /// <summary>保存所属实例的now状态。</summary>
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        /// <summary>获取Utc Now。</summary>
        public override DateTimeOffset GetUtcNow() => _now;

        // 测试推进时间而不等待真实锁定窗口。
        public void Advance(TimeSpan delta) => _now += delta;
    }
}