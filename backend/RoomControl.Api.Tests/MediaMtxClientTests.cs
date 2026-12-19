using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class MediaMtxClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task IsAvailableAsync_ReportsControlApiResponse(HttpStatusCode status, bool expected)
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests, status));
        var client = CreateClient(http);

        Assert.Equal(expected, await client.IsAvailableAsync(CancellationToken.None));
        Assert.Equal((HttpMethod.Get, "/v3/paths/list", null), Assert.Single(requests));
    }

    [Fact]
    public async Task IsAvailableAsync_WhenConnectionFails_ReturnsFalse()
    {
        using var http = new HttpClient(new FailingHandler());
        Assert.False(await CreateClient(http).IsAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IsAvailableAsync_WhenControlApiTimesOut_ReturnsFalse()
    {
        using var http = new HttpClient(new TimeoutHandler());
        Assert.False(await CreateClient(http).IsAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IsAvailableAsync_WhenCancelled_PropagatesCancellation()
    {
        using var http = new HttpClient(new FailingHandler());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateClient(http).IsAvailableAsync(cancellation.Token));
    }

    [Theory]
    [InlineData("{\"version\":\"v1.22.1\"}", "v1.22.1")]
    [InlineData("{\"version\":\"custom-build\"}", "custom-build")]
    public async Task GetVersionAsync_ReturnsRunningInstanceVersion(string body, string expected)
    {
        using var http = new HttpClient(new VersionHandler(HttpStatusCode.OK, body));
        Assert.Equal(expected, await CreateClient(http).GetVersionAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task GetVersionAsync_WhenResponseIsInvalid_ReportsUnavailable(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new VersionHandler(status, body));
        await Assert.ThrowsAsync<CameraUnavailableException>(
            () => CreateClient(http).GetVersionAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SetPath_AddsAuthenticatedOnDemandRtspSource()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests));
        var client = CreateClient(http);
        var roomId = Guid.NewGuid();

        await client.SetPathAsync(
            roomId,
            "rtsp://192.168.1.64:554/stream",
            "camera-admin",
            "p@ss:word",
            CancellationToken.None);

        Assert.Collection(
            requests,
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.EndsWith($"/v3/config/paths/get/room-{roomId:N}", request.Path);
            },
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.EndsWith($"/v3/config/paths/add/room-{roomId:N}", request.Path);
                using var body = JsonDocument.Parse(request.Body!);
                Assert.True(body.RootElement.GetProperty("sourceOnDemand").GetBoolean());
                Assert.Equal("tcp", body.RootElement.GetProperty("rtspTransport").GetString());
                var source = body.RootElement.GetProperty("source").GetString()!;
                Assert.Contains("camera-admin:p%40ss%3Aword@", source);
                Assert.Contains("192.168.1.64:554/stream", source);
            });
    }

    [Fact]
    public async Task SetPath_UpdatesExistingPath()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests, HttpStatusCode.OK));
        var client = CreateClient(http);

        await client.SetPathAsync(
            Guid.NewGuid(),
            "rtsp://camera.example.com:554/live",
            string.Empty,
            string.Empty,
            CancellationToken.None);
        using var body = JsonDocument.Parse(requests[1].Body!);
        Assert.False(body.RootElement.TryGetProperty("sourceOnDemand", out _));
    }

    [Fact]
    public async Task SetPath_PreservesDahuaQueryWithCredentials()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests));
        var client = CreateClient(http);

        await client.SetPathAsync(
            Guid.NewGuid(),
            "rtsp://192.168.1.64:554/cam/realmonitor?channel=2&subtype=1",
            "admin",
            "p@ss:word",
            CancellationToken.None);

        using var body = JsonDocument.Parse(requests[1].Body!);
        var source = body.RootElement.GetProperty("source").GetString()!;
        Assert.Contains("admin:p%40ss%3Aword@", source);
        Assert.EndsWith("/cam/realmonitor?channel=2&subtype=1", source);
    }

    [Fact]
    public async Task SetRecording_EnablesAndConfiguresMp4Recording()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests));
        var client = CreateClient(http);
        var roomId = Guid.NewGuid();
        var recordPath = CameraRecordingService.BuildRecordPath(
            @"C:\RoomControl\data\recordings\room",
            new Room { Building = "教学楼", Floor = "三层", Name = "301" });

        await client.SetRecordingAsync(
            roomId,
            "rtsp://192.168.1.64:554/stream",
            "admin",
            "secret",
            recordPath,
            true,
            CancellationToken.None);

        using var body = JsonDocument.Parse(requests[1].Body!);
        Assert.True(body.RootElement.GetProperty("record").GetBoolean());
        Assert.False(body.RootElement.GetProperty("sourceOnDemand").GetBoolean());
        var template = body.RootElement.GetProperty("recordPath").GetString()!;
        Assert.Contains("/%path/", template);
        Assert.EndsWith("/教学楼_三层_301_%Y-%m-%d_%H-%M-%S-%f", template);
        Assert.DoesNotContain(".mp4", template);
        Assert.Equal("fmp4", body.RootElement.GetProperty("recordFormat").GetString());
    }

    [Fact]
    public void RecordingPath_SanitizesUnsafeNamesAndBoundsFilenameLength()
    {
        var room = new Room
        {
            Building = "../教学%Y楼",
            Floor = "三/四层",
            Name = "长教室名称长教室名称长教室名称长教室名称"
        };
        var path = CameraRecordingService.BuildRecordPath(@"C:\recordings\session", room);
        var name = Path.GetFileName(path);
        Assert.StartsWith("___教学_Y楼_三_四层_", name);
        Assert.EndsWith("_%Y-%m-%d_%H-%M-%S-%f", name);
        Assert.DoesNotContain(".mp4", name);
        Assert.Contains(room.Name, name);
        Assert.True(Encoding.UTF8.GetByteCount(name + ".mp4") <= 255);
    }

    [Fact]
    public void RecordingPath_RejectsNamesThatExceedFilesystemLimit()
    {
        var room = new Room { Building = new string('楼', 60), Floor = "三层", Name = new string('室', 60) };
        Assert.Throws<ArgumentException>(() => CameraRecordingService.BuildRecordPath("recordings", room));
    }

    [Fact]
    public async Task StopRecording_RestoresOnDemandSource()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests, HttpStatusCode.OK));
        Assert.True(await CreateClient(http).StopRecordingAsync(Guid.NewGuid(), CancellationToken.None));
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.False(body.RootElement.GetProperty("record").GetBoolean());
        Assert.True(body.RootElement.GetProperty("sourceOnDemand").GetBoolean());
    }

    [Fact]
    public async Task StopRecording_MissingPathReturnsFalse_ButOtherFailuresThrow()
    {
        using var missing = new HttpClient(new RecordingHandler([], HttpStatusCode.NotFound));
        Assert.False(await CreateClient(missing).StopRecordingAsync(Guid.NewGuid(), CancellationToken.None));
        using var unavailable = new HttpClient(new RecordingHandler([], HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<CameraUnavailableException>(
            () => CreateClient(unavailable).StopRecordingAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task IsRecording_RequiresMatchingSessionPathAndEnabledRecording()
    {
        var directory = Path.GetFullPath(Path.Combine("recordings", "session"));
        var template = directory.Replace('\\', '/') + "/%path/segment";
        async Task<bool> Check(bool record, string path)
        {
            using var http = new HttpClient(new PathConfigHandler(JsonSerializer.Serialize(new { record, recordPath = path })));
            return await CreateClient(http).IsRecordingAsync(Guid.NewGuid(), directory, CancellationToken.None);
        }

        Assert.True(await Check(true, template));
        Assert.False(await Check(false, template));
        Assert.False(await Check(true, directory.Replace('\\', '/') + "-other/%path/segment"));

        using var invalid = new HttpClient(new PathConfigHandler("{}"));
        await Assert.ThrowsAsync<CameraUnavailableException>(
            () => CreateClient(invalid).IsRecordingAsync(Guid.NewGuid(), directory, CancellationToken.None));
    }

    [Fact]
    public async Task SetPath_ReportsManagementApiFailure()
    {
        using var http = new HttpClient(new RecordingHandler([], HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable));
        var client = CreateClient(http);

        await Assert.ThrowsAsync<CameraUnavailableException>(() => client.SetPathAsync(
            Guid.NewGuid(),
            "rtsp://camera.example.com:554/live",
            string.Empty,
            string.Empty,
            CancellationToken.None));
    }

    private static MediaMtxClient CreateClient(HttpClient http)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MediaMtxApiUrl"] = "http://127.0.0.1:9997"
            })
            .Build();
        return new MediaMtxClient(http, configuration);
    }

    private sealed class RecordingHandler(
        List<(HttpMethod Method, string Path, string? Body)> requests,
        HttpStatusCode firstStatus = HttpStatusCode.NotFound,
        HttpStatusCode nextStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        private int _requestCount;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            var status = _requestCount++ == 0 ? firstStatus : nextStatus;
            return new HttpResponseMessage(status);
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new HttpRequestException("Connection failed");
        }
    }

    private sealed class PathConfigHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }

    private sealed class VersionHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal("/v3/info", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The delay should only end on cancellation.");
        }
    }
}
