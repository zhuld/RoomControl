using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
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
    private readonly ServiceProvider services;

    public QuartzSchedulerFixture()
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddQuartz();
        collection.AddSingleton(SiteTimeZone.ForTimeZone(TimeZoneInfo.Local));
        services = collection.BuildServiceProvider();
    }

    public ScheduleService CreateService(IDbContextFactory<ControlDbContext> contextFactory) =>
        new(
            contextFactory,
            services.GetRequiredService<ISchedulerFactory>(),
            services.GetRequiredService<SiteTimeZone>(),
            services.GetRequiredService<ILogger<ScheduleService>>());

    public ISchedulerFactory SchedulerFactory => services.GetRequiredService<ISchedulerFactory>();

    public ConfigTransferService CreateConfigTransferService(
        IDbContextFactory<ControlDbContext> contextFactory,
        ScheduleService scheduleService)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MediaMtxApiUrl"] = "http://mediamtx.test"
            })
            .Build();
        var mediaMtx = new MediaMtxClient(new HttpClient(new MediaMtxStubHandler()), configuration);
        var recordings = new CameraRecordingService(contextFactory, mediaMtx, TestSecrets.Protector,
            configuration, new TestEnvironment(), services.GetRequiredService<ILogger<CameraRecordingService>>());
        return new(
            contextFactory,
            scheduleService,
            services.GetRequiredService<ISchedulerFactory>(),
            services.GetRequiredService<SiteTimeZone>(),
            TestSecrets.Protector,
            mediaMtx,
            recordings,
            new ControllerConfigNotifier(),
            services.GetRequiredService<ILogger<ConfigTransferService>>());
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class MediaMtxStubHandler : HttpMessageHandler
    {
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
    }
}
