using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证Media Mtx Process Service Tests相关行为及约束。</summary>
public sealed class MediaMtxProcessServiceTests
{
    [Theory]
    [InlineData("INF", LogLevel.Information)]
    /// <summary>执行Log Output_Preserves Severity And Redacts Rtsp Credentials的具体处理。</summary>
    [InlineData("WAR", LogLevel.Warning)]
    /// <summary>执行Log Output_Preserves Severity And Redacts Rtsp Credentials的具体处理。</summary>
    [InlineData("ERR", LogLevel.Error)]
    public void LogOutput_PreservesSeverityAndRedactsRtspCredentials(string severity, LogLevel expected)
    {
        // logger：保存logger值。
        var logger = new CaptureLogger<MediaMtxProcessService>();
        MediaMtxProcessService.LogOutput(logger,
            $"2026/12/20 15:58:11 {severity} [RTSP source] rtsp://user:secret@camera/live");

        // entry：集合或映射中的单个条目。
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(expected, entry.Level);
        Assert.Contains("rtsp://[redacted]@camera/live", entry.Message);
        Assert.DoesNotContain("secret", entry.Message);
    }

    /// <summary>执行启动Async_When Disabled_Does Not Require Media Mtx Files处理。</summary>
    [Fact]
    public async Task StartAsync_WhenDisabled_DoesNotRequireMediaMtxFiles()
    {
        // services：保存services值。
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        // service：新创建的 本次调用的业务服务。
        var service = new MediaMtxProcessService(
            CreateConfiguration(("Camera:MediaMtx:Enabled", "false")),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment(),
            NullLogger<MediaMtxProcessService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);
    }

    /// <summary>执行启动Async_When Executable Is Missing_Fails Explicitly处理。</summary>
    [Fact]
    public async Task StartAsync_WhenExecutableIsMissing_FailsExplicitly()
    {
        // services：保存services值。
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        // service：新创建的 本次调用的业务服务。
        var service = new MediaMtxProcessService(
            CreateConfiguration(
                ("Camera:MediaMtx:Enabled", "true"),
                ("Camera:MediaMtx:ExecutablePath", Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))),
                ("Camera:MediaMtx:ConfigPath", Path.Combine(AppContext.BaseDirectory, "mediamtx.yml"))),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment(),
            NullLogger<MediaMtxProcessService>.Instance);

        await Assert.ThrowsAsync<FileNotFoundException>(() => service.StartAsync(CancellationToken.None));
    }

    /// <summary>执行启动Async_In Development_Uses Project Directory For Default Executable处理。</summary>
    [Fact]
    public async Task StartAsync_InDevelopment_UsesProjectDirectoryForDefaultExecutable()
    {
        // services：保存services值。
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        // root：目录或查找范围的根路径。
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        // service：新创建的 本次调用的业务服务。
        var service = new MediaMtxProcessService(
            CreateConfiguration(),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment { EnvironmentName = Environments.Development, ContentRootPath = root },
            NullLogger<MediaMtxProcessService>.Instance);

        // error：异步操作返回的 本次捕获或需报告的错误。
        var error = await Assert.ThrowsAsync<FileNotFoundException>(
            () => service.StartAsync(CancellationToken.None));

        // executableName：保存名称。
        var executableName = OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx";
        Assert.Equal(Path.Combine(root, "mediamtx", executableName), error.FileName);
    }

    /// <summary>关闭进程管理时拒绝手动启停或重启 MediaMTX。</summary>
    [Fact]
    public async Task ManagedControl_WhenDisabled_RejectsLifecycleChanges()
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var service = new MediaMtxProcessService(
            CreateConfiguration(("Camera:MediaMtx:Enabled", "false")),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment(),
            NullLogger<MediaMtxProcessService>.Instance);

        Assert.False(service.IsManaged);
        await Assert.ThrowsAsync<ConflictException>(() => service.StartManagedAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ConflictException>(() => service.StopManagedAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ConflictException>(() => service.RestartManagedAsync(CancellationToken.None));
    }

    /// <summary>创建Configuration。</summary>
    private static IConfiguration CreateConfiguration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(value => value.Key, value => (string?)value.Value))
            .Build();

    /// <summary>表示Test Environment相关的数据和职责。</summary>
    private sealed class TestEnvironment : IHostEnvironment
    {
        /// <summary>获取或设置EnvironmentName的当前值。</summary>
        public string EnvironmentName { get; set; } = Environments.Production;
        /// <summary>获取或设置ApplicationName的当前值。</summary>
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        /// <summary>获取或设置ContentRootPath的当前值。</summary>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        /// <summary>获取或设置ContentRootFileProvider的当前值。</summary>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
