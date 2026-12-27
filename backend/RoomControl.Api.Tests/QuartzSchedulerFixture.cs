using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Data.Sqlite;
using Quartz;
using System.Net;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>
/// Quartz 的日志提供程序是进程级静态状态：多个测试各自 AddQuartz 并释放容器会让后建的调度器
/// 引用已释放的 LoggerFactory。这里让整个集合共享唯一一个调度器宿主，容器直到集合结束才释放。
/// </summary>
public sealed class QuartzSchedulerFixture : IDisposable
{
    /// <summary>保存用于services的类型级状态。</summary>
    private readonly ServiceProvider services;
    private readonly List<(ServiceProvider Provider, SqliteConnection Connection)> mediaStores = [];

    /// <summary>执行Quartz Scheduler Fixture的具体处理。</summary>
    public QuartzSchedulerFixture()
    {
        // collection：保存collection值。
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddQuartz();
        collection.AddSingleton(SiteTimeZone.ForTimeZone(TimeZoneInfo.Local));
        collection.AddSingleton<RecordingPreviewService>();
        collection.AddSingleton<MediaOperationCoordinator>();
        services = collection.BuildServiceProvider();
    }

    /// <summary>创建Service。</summary>
    public ScheduleService CreateService(IDbContextFactory<ControlDbContext> contextFactory) =>
        new(
            contextFactory,
            services.GetRequiredService<ISchedulerFactory>(),
            services.GetRequiredService<SiteTimeZone>(),
            services.GetRequiredService<ILogger<ScheduleService>>());

    /// <summary>获取或设置SchedulerFactory的当前值。</summary>
    public ISchedulerFactory SchedulerFactory => services.GetRequiredService<ISchedulerFactory>();

    public IDbContextFactory<MediaDbContext> CreateMediaContextFactory()
    {
        var connection = new SqliteConnection($"Data Source=file:media-{Guid.NewGuid():N}?mode=memory&cache=shared");
        connection.Open();
        var collection = new ServiceCollection();
        collection.AddDbContextFactory<MediaDbContext>(options => options.UseSqlite(connection));
        var provider = collection.BuildServiceProvider();
        mediaStores.Add((provider, connection));
        var factory = provider.GetRequiredService<IDbContextFactory<MediaDbContext>>();
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
        return factory;
    }

    /// <summary>创建Config Transfer Service。</summary>
    public ConfigTransferService CreateConfigTransferService(
        IDbContextFactory<ControlDbContext> contextFactory,
        IDbContextFactory<MediaDbContext> mediaContextFactory,
        ScheduleService scheduleService)
    {
        // configuration：保存configuration值。
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MediaMtxApiUrl"] = "http://mediamtx.test"
            })
            .Build();
        // mediaMtx：保存media Mtx值。
        var mediaMtx = new MediaMtxClient(new HttpClient(new MediaMtxStubHandler()), configuration);
        // recordings：新创建的 本次查询到的录像集合。
        var recordings = new CameraRecordingService(mediaContextFactory, new MediaRoomCatalog(contextFactory),
            mediaMtx, TestSecrets.Protector,
            configuration, new TestEnvironment(),
            services.GetRequiredService<RecordingPreviewService>(),
            services.GetRequiredService<MediaOperationCoordinator>(),
            services.GetRequiredService<ILogger<CameraRecordingService>>());
        return new(
            contextFactory,
            scheduleService,
            services.GetRequiredService<ISchedulerFactory>(),
            services.GetRequiredService<SiteTimeZone>(),
            TestSecrets.Protector,
            mediaMtx,
            recordings,
            services.GetRequiredService<MediaOperationCoordinator>(),
            new ControllerConfigNotifier(),
            services.GetRequiredService<ILogger<ConfigTransferService>>());
    }

    /// <summary>表示Test Environment相关的数据和职责。</summary>
    private sealed class TestEnvironment : IHostEnvironment
    {
        /// <summary>获取或设置EnvironmentName的当前值。</summary>
        public string EnvironmentName { get; set; } = Environments.Development;
        /// <summary>获取或设置ApplicationName的当前值。</summary>
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        /// <summary>获取或设置ContentRootPath的当前值。</summary>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        /// <summary>获取或设置ContentRootFileProvider的当前值。</summary>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>表示Media Mtx Stub Handler相关的数据和职责。</summary>
    private sealed class MediaMtxStubHandler : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(
                request.Method == HttpMethod.Delete ? HttpStatusCode.NotFound : HttpStatusCode.OK));
    }

    // 故意不释放容器：Quartz 会把 LoggerFactory 保存在进程级静态字段中，
    // 释放后若其它测试宿主再次使用调度器，就会访问已释放的 LoggerFactory。
    public void Dispose()
    {
        foreach (var (provider, connection) in mediaStores)
        {
            provider.Dispose();
            connection.Dispose();
        }
    }
}
