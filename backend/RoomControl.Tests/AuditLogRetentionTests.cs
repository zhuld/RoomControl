using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证日志保留天数的默认值、校验与过期记录清理。</summary>
public sealed class AuditLogRetentionTests
{
    /// <summary>执行Purge Expired Removes Logs Older Than Default Retention的具体处理。</summary>
    [Fact]
    public async Task PurgeExpiredRemovesLogsOlderThanDefaultRetention()
    {
        // now：保存now值。
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        // fixture：保存fixture值。
        await using var fixture = await RetentionFixture.CreateAsync(now);

        await fixture.AddLogAsync(now.AddDays(-61), "expired");
        await fixture.AddLogAsync(now.AddDays(-60), "boundary");
        await fixture.AddLogAsync(now.AddDays(-1), "recent");

        // deleted：保存deleted值。
        var deleted = await fixture.Service.PurgeExpiredAsync(CancellationToken.None);

        Assert.Equal(1, deleted);
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await fixture.ContextFactory.CreateDbContextAsync();
        // actions：保存actions值。
        var actions = await db.AuditLogs.Select(log => log.Action).ToListAsync();
        Assert.DoesNotContain("expired", actions);
        Assert.Contains("boundary", actions);
        Assert.Contains("recent", actions);
    }

    /// <summary>执行Zero Retention Keeps All Logs的具体处理。</summary>
    [Fact]
    public async Task ZeroRetentionKeepsAllLogs()
    {
        // now：保存now值。
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        // fixture：保存fixture值。
        await using var fixture = await RetentionFixture.CreateAsync(now);

        Assert.Equal(
            SiteSettings.DefaultLogRetentionDays,
            await fixture.Service.GetRetentionDaysAsync(CancellationToken.None));

        await fixture.AddLogAsync(now.AddDays(-365), "old");
        await fixture.Service.SetRetentionDaysAsync(0, CancellationToken.None);

        Assert.Equal(0, await fixture.Service.PurgeExpiredAsync(CancellationToken.None));
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await fixture.ContextFactory.CreateDbContextAsync();
        Assert.True(await db.AuditLogs.AnyAsync(log => log.Action == "old"));
    }

    [Theory]
    /// <summary>执行Rejects Retention Days Out Of Range的具体处理。</summary>
    [InlineData(-1)]
    /// <summary>执行Rejects Retention Days Out Of Range的具体处理。</summary>
    [InlineData(AuditLogRetentionService.MaxRetentionDays + 1)]
    public async Task RejectsRetentionDaysOutOfRange(int days)
    {
        // fixture：保存fixture值。
        await using var fixture = await RetentionFixture.CreateAsync(DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.SetRetentionDaysAsync(days, CancellationToken.None));
    }

    /// <summary>表示Fixed Time Provider相关的数据和职责。</summary>
    /// <summary>执行Fixed Time Provider的具体处理。</summary>
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        /// <summary>获取Utc Now。</summary>
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>表示Retention Fixture相关的数据和职责。</summary>
    private sealed class RetentionFixture : IAsyncDisposable
    {
        /// <summary>保存用于connection的类型级状态。</summary>
        private readonly SqliteConnection connection;
        /// <summary>保存用于provider的类型级状态。</summary>
        private readonly ServiceProvider provider;

        /// <summary>执行Retention Fixture的具体处理。</summary>
        private RetentionFixture(SqliteConnection connection, ServiceProvider provider)
        {
            this.connection = connection;
            this.provider = provider;
        }

        /// <summary>获取或设置ContextFactory的当前值。</summary>
        public IDbContextFactory<ControlDbContext> ContextFactory =>
            provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();

        /// <summary>获取或设置Service的当前值。</summary>
        public AuditLogRetentionService Service =>
            provider.GetRequiredService<AuditLogRetentionService>();

        /// <summary>创建Create。</summary>
        public static async Task<RetentionFixture> CreateAsync(DateTimeOffset now)
        {
            // connection：新创建的 已建立或待关闭的连接。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            // services：保存services值。
            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connection));
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
            services.AddSingleton<AuditLogRetentionService>();
            // provider：保存provider值。
            var provider = services.BuildServiceProvider();

            // factory：保存factory值。
            var factory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
            }

            return new RetentionFixture(connection, provider);
        }

        /// <summary>执行添加Log处理。</summary>
        public async Task AddLogAsync(DateTimeOffset occurredAtUtc, string action)
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await ContextFactory.CreateDbContextAsync();
            db.AuditLogs.Add(new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = action,
                Actor = "tester",
                OccurredAtUtc = occurredAtUtc
            });
            await db.SaveChangesAsync();
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
