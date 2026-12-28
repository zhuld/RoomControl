using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证审计写入会截断超长字段，避免数据库列长度导致整条日志丢失。</summary>
public sealed class AuditLogWriterTests
{
    /// <summary>将Async_Truncates Fields To Column Limits写入目标。</summary>
    [Fact]
    public async Task WriteAsync_TruncatesFieldsToColumnLimits()
    {
        // fixture：保存fixture值。
        await using var fixture = await WriterFixture.CreateAsync();

        await fixture.Writer.WriteAsync(
            AuditLogCategories.Configuration,
            new string('a', 400),
            new string('b', 600),
            new string('c', 80),
            statusCode: 200);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await fixture.ContextFactory.CreateDbContextAsync();
        // log：保存log值。
        var log = await db.AuditLogs.SingleAsync();
        Assert.Equal(300, log.Action.Length);
        Assert.EndsWith("…", log.Action);
        Assert.Equal(512, log.Target.Length);
        Assert.EndsWith("…", log.Target);
        Assert.Equal(60, log.Actor.Length);
        Assert.Equal(200, log.StatusCode);
    }

    /// <summary>将Async_Keeps Values Within Limits写入目标。</summary>
    [Fact]
    public async Task WriteAsync_KeepsValuesWithinLimits()
    {
        // fixture：保存fixture值。
        await using var fixture = await WriterFixture.CreateAsync();

        await fixture.Writer.WriteAsync(
            AuditLogCategories.Configuration,
            "创建教室",
            "教室「A楼 · 1F · R101」",
            "admin",
            statusCode: 201);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await fixture.ContextFactory.CreateDbContextAsync();
        // log：保存log值。
        var log = await db.AuditLogs.SingleAsync();
        Assert.Equal("创建教室", log.Action);
        Assert.Equal("教室「A楼 · 1F · R101」", log.Target);
        Assert.Equal("admin", log.Actor);
    }

    /// <summary>表示Writer Fixture相关的数据和职责。</summary>
    private sealed class WriterFixture : IAsyncDisposable
    {
        /// <summary>保存用于connection的类型级状态。</summary>
        private readonly SqliteConnection connection;
        /// <summary>保存用于provider的类型级状态。</summary>
        private readonly ServiceProvider provider;

        /// <summary>将r Fixture写入目标。</summary>
        private WriterFixture(SqliteConnection connection, ServiceProvider provider)
        {
            this.connection = connection;
            this.provider = provider;
        }

        /// <summary>获取或设置ContextFactory的当前值。</summary>
        public IDbContextFactory<ControlDbContext> ContextFactory =>
            provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();

        /// <summary>获取或设置Writer的当前值。</summary>
        public AuditLogWriter Writer => provider.GetRequiredService<AuditLogWriter>();

        /// <summary>创建Create。</summary>
        public static async Task<WriterFixture> CreateAsync()
        {
            // connection：新创建的 已建立或待关闭的连接。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            // services：保存services值。
            var services = new ServiceCollection();
            services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connection));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<AuditLogWriter>();
            // provider：保存provider值。
            var provider = services.BuildServiceProvider();

            // factory：保存factory值。
            var factory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
            }

            return new WriterFixture(connection, provider);
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
