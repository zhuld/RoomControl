using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class MediaMtxProcessServiceTests
{
    [Theory]
    [InlineData("INF", LogLevel.Information)]
    [InlineData("WAR", LogLevel.Warning)]
    [InlineData("ERR", LogLevel.Error)]
    public void LogOutput_PreservesSeverityAndRedactsRtspCredentials(string severity, LogLevel expected)
    {
        var logger = new CaptureLogger<MediaMtxProcessService>();
        MediaMtxProcessService.LogOutput(logger,
            $"2026/12/20 15:58:11 {severity} [RTSP source] rtsp://user:secret@camera/live");

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(expected, entry.Level);
        Assert.Contains("rtsp://[redacted]@camera/live", entry.Message);
        Assert.DoesNotContain("secret", entry.Message);
    }

    [Fact]
    public async Task StartAsync_WhenDisabled_DoesNotRequireMediaMtxFiles()
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var service = new MediaMtxProcessService(
            CreateConfiguration(("Camera:MediaMtx:Enabled", "false")),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment(),
            NullLogger<MediaMtxProcessService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StartAsync_WhenExecutableIsMissing_FailsExplicitly()
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var service = new MediaMtxProcessService(
            CreateConfiguration(
                ("Camera:MediaMtx:Enabled", "true"),
                ("Camera:MediaMtx:ExecutablePath", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))),
                ("Camera:MediaMtx:ConfigPath", Path.Combine(Path.GetTempPath(), "mediamtx.yml"))),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment(),
            NullLogger<MediaMtxProcessService>.Instance);

        await Assert.ThrowsAsync<FileNotFoundException>(() => service.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StartAsync_InDevelopment_UsesProjectDirectoryForDefaultExecutable()
    {
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var service = new MediaMtxProcessService(
            CreateConfiguration(),
            services.GetRequiredService<IHttpClientFactory>(),
            new TestEnvironment { EnvironmentName = Environments.Development, ContentRootPath = root },
            NullLogger<MediaMtxProcessService>.Instance);

        var error = await Assert.ThrowsAsync<FileNotFoundException>(
            () => service.StartAsync(CancellationToken.None));

        var executableName = OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx";
        Assert.Equal(Path.Combine(root, "mediamtx", executableName), error.FileName);
    }

    private static IConfiguration CreateConfiguration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(value => value.Key, value => (string?)value.Value))
            .Build();

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
