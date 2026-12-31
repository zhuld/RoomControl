using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证Media Mtx Client Tests相关行为及约束。</summary>
public sealed class MediaMtxClientTests
{
    [Theory]
    /// <summary>判断是否满足Is Available Async_Reports Control Api Response条件。</summary>
    [InlineData(HttpStatusCode.OK, true)]
    /// <summary>判断是否满足Is Available Async_Reports Control Api Response条件。</summary>
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task IsAvailableAsync_ReportsControlApiResponse(HttpStatusCode status, bool expected)
    {
        // requests：保存requests值。
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler(requests, status));
        // client：远程通信客户端。
        var client = CreateClient(http);

        Assert.Equal(expected, await client.IsAvailableAsync(CancellationToken.None));
        Assert.Equal((HttpMethod.Get, "/v3/paths/list", null), Assert.Single(requests));
    }

    /// <summary>判断是否满足Is Available Async_When Connection Fails_Returns False条件。</summary>
    [Fact]
    public async Task IsAvailableAsync_WhenConnectionFails_ReturnsFalse()
    {
        // http：保存http值。
        using var http = new HttpClient(new FailingHandler());
        Assert.False(await CreateClient(http).IsAvailableAsync(CancellationToken.None));
    }

    /// <summary>判断是否满足Is Available Async_When Control Api Times Out_Returns False条件。</summary>
    [Fact]
    public async Task IsAvailableAsync_WhenControlApiTimesOut_ReturnsFalse()
    {
        // http：保存http值。
        using var http = new HttpClient(new TimeoutHandler());
        Assert.False(await CreateClient(http).IsAvailableAsync(CancellationToken.None));
    }

    /// <summary>判断是否满足Is Available Async_When Cancelled_Propagates Cancellation条件。</summary>
    [Fact]
    public async Task IsAvailableAsync_WhenCancelled_PropagatesCancellation()
    {
        // http：保存http值。
        using var http = new HttpClient(new FailingHandler());
        // cancellation：保存cancellation值。
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateClient(http).IsAvailableAsync(cancellation.Token));
    }

    [Theory]
    /// <summary>获取Version Async_Returns Running Instance Version。</summary>
    [InlineData("{\"version\":\"v1.23.0\"}", "v1.23.0")]
    /// <summary>获取Version Async_Returns Running Instance Version。</summary>
    [InlineData("{\"version\":\"custom-build\"}", "custom-build")]
    public async Task GetVersionAsync_ReturnsRunningInstanceVersion(string body, string expected)
    {
        // http：保存http值。
        using var http = new HttpClient(new VersionHandler(HttpStatusCode.OK, body));
        Assert.Equal(expected, await CreateClient(http).GetVersionAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    /// <summary>获取Version Async_When Response Is Invalid_Reports Unavailable。</summary>
    [InlineData(HttpStatusCode.OK, "{}")]
    /// <summary>获取Version Async_When Response Is Invalid_Reports Unavailable。</summary>
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task GetVersionAsync_WhenResponseIsInvalid_ReportsUnavailable(HttpStatusCode status, string body)
    {
        // http：保存http值。
        using var http = new HttpClient(new VersionHandler(status, body));
        await Assert.ThrowsAsync<CameraUnavailableException>(
            () => CreateClient(http).GetVersionAsync(CancellationToken.None));
    }

    /// <summary>设置Path_Adds Authenticated On Demand Rtsp Source。</summary>
    [Fact]
    public async Task SetPath_AddsAuthenticatedOnDemandRtspSource()
    {
        // requests：保存requests值。
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler(requests));
        // client：远程通信客户端。
        var client = CreateClient(http);
        // roomId：当前教室的唯一标识。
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
                // body：保存body值。
                using var body = JsonDocument.Parse(request.Body!);
                Assert.True(body.RootElement.GetProperty("sourceOnDemand").GetBoolean());
                Assert.Equal("tcp", body.RootElement.GetProperty("rtspTransport").GetString());
                // source：保存source值。
                var source = body.RootElement.GetProperty("source").GetString()!;
                Assert.Contains("camera-admin:p%40ss%3Aword@", source);
                Assert.Contains("192.168.1.64:554/stream", source);
            });
    }

    /// <summary>设置Path_Updates Existing Path。</summary>
    [Fact]
    public async Task SetPath_UpdatesExistingPath()
    {
        // requests：保存requests值。
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler(requests, HttpStatusCode.OK));
        // client：远程通信客户端。
        var client = CreateClient(http);

        await client.SetPathAsync(
            Guid.NewGuid(),
            "rtsp://camera.example.com:554/live",
            string.Empty,
            string.Empty,
            CancellationToken.None);
        // body：保存body值。
        using var body = JsonDocument.Parse(requests[1].Body!);
        Assert.False(body.RootElement.TryGetProperty("sourceOnDemand", out _));
    }

    /// <summary>设置Path_Preserves Dahua Query With Credentials。</summary>
    [Fact]
    public async Task SetPath_PreservesDahuaQueryWithCredentials()
    {
        // requests：保存requests值。
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler(requests));
        // client：远程通信客户端。
        var client = CreateClient(http);

        await client.SetPathAsync(
            Guid.NewGuid(),
            "rtsp://192.168.1.64:554/cam/realmonitor?channel=2&subtype=1",
            "admin",
            "p@ss:word",
            CancellationToken.None);

        // body：保存body值。
        using var body = JsonDocument.Parse(requests[1].Body!);
        // source：保存source值。
        var source = body.RootElement.GetProperty("source").GetString()!;
        Assert.Contains("admin:p%40ss%3Aword@", source);
        Assert.EndsWith("/cam/realmonitor?channel=2&subtype=1", source);
    }

    /// <summary>设置Recording_Enables And Configures Mp4 Recording。</summary>
    [Fact]
    public async Task SetRecording_EnablesAndConfiguresMp4Recording()
    {
        // requests：保存requests值。
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler(requests));
        // client：远程通信客户端。
        var client = CreateClient(http);
        // roomId：当前教室的唯一标识。
        var roomId = Guid.NewGuid();
        // recordPath：record Path文件或目录路径。
        var recordPath = CameraRecordingService.BuildRecordPath(
            @"C:\RoomControl\data\recordings\room",
            new Room { Building = "教学楼", Floor = "三层", Name = "301" });

        await client.SetRecordingAsync(roomId, recordPath, "relay-token", CancellationToken.None);

        Assert.Collection(
            requests,
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.EndsWith($"/v3/config/paths/get/recording-{roomId:N}", request.Path);
            },
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.EndsWith($"/v3/config/paths/add/recording-{roomId:N}", request.Path);
                // body：保存body值。
                using var body = JsonDocument.Parse(request.Body!);
                Assert.True(body.RootElement.GetProperty("record").GetBoolean());
                Assert.False(body.RootElement.GetProperty("sourceOnDemand").GetBoolean());
                // 录像路径经本机回环 RTSP 中转读取预览路径，并携带按教室绑定的中转令牌。
                Assert.Equal(
                    $"rtsp://127.0.0.1:8554/room-{roomId:N}?roomControlRelayToken=relay-token",
                    body.RootElement.GetProperty("source").GetString());
                // template：保存template值。
                var template = body.RootElement.GetProperty("recordPath").GetString()!;
                Assert.Contains("/%path/", template);
                Assert.EndsWith("/教学楼_三层_301_%Y-%m-%d_%H-%M-%S-%f", template);
                Assert.DoesNotContain(".mp4", template);
                Assert.Equal("fmp4", body.RootElement.GetProperty("recordFormat").GetString());
            });
    }

    /// <summary>执行Recording Path_Sanitizes Unsafe Names And Bounds Filename Length的具体处理。</summary>
    [Fact]
    public void RecordingPath_SanitizesUnsafeNamesAndBoundsFilenameLength()
    {
        // room：新创建的 当前关联的教室。
        var room = new Room
        {
            Building = "../教学%Y楼",
            Floor = "三/四层",
            Name = "长教室名称长教室名称长教室名称长教室名称"
        };
        // path：文件或资源的完整路径。
        var path = CameraRecordingService.BuildRecordPath(@"C:\recordings\session", room);
        // name：用于匹配或展示的名称。
        var name = Path.GetFileName(path);
        Assert.StartsWith("___教学_Y楼_三_四层_", name);
        Assert.EndsWith("_%Y-%m-%d_%H-%M-%S-%f", name);
        Assert.DoesNotContain(".mp4", name);
        Assert.Contains(room.Name, name);
        Assert.True(Encoding.UTF8.GetByteCount(name + ".mp4") <= 255);
    }

    /// <summary>执行Recording Path_Rejects Names That Exceed Filesystem Limit的具体处理。</summary>
    [Fact]
    public void RecordingPath_RejectsNamesThatExceedFilesystemLimit()
    {
        // room：新创建的 当前关联的教室。
        var room = new Room { Building = new string('楼', 60), Floor = "三层", Name = new string('室', 60) };
        Assert.Throws<ArgumentException>(() => CameraRecordingService.BuildRecordPath("recordings", room));
    }

    /// <summary>停止录像删除独立录像路径，不改动预览路径。</summary>
    [Fact]
    public async Task StopRecording_DeletesIndependentRecordingPath()
    {
        // requests：保存requests值。
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler(requests, HttpStatusCode.OK));
        // roomId：当前教室的唯一标识。
        var roomId = Guid.NewGuid();
        Assert.True(await CreateClient(http).StopRecordingAsync(roomId, CancellationToken.None));
        // request：当前请求或待发送请求。
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.EndsWith($"/v3/config/paths/delete/recording-{roomId:N}", request.Path);
        Assert.Null(request.Body);
    }

    /// <summary>执行停止Recording_Missing Path Returns False_But Other Failures Throw处理。</summary>
    [Fact]
    public async Task StopRecording_MissingPathReturnsFalse_ButOtherFailuresThrow()
    {
        // missing：保存missing值。
        using var missing = new HttpClient(new RecordingHandler([], HttpStatusCode.NotFound));
        Assert.False(await CreateClient(missing).StopRecordingAsync(Guid.NewGuid(), CancellationToken.None));
        // unavailable：保存unavailable值。
        using var unavailable = new HttpClient(new RecordingHandler([], HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<CameraUnavailableException>(
            () => CreateClient(unavailable).StopRecordingAsync(Guid.NewGuid(), CancellationToken.None));
    }

    /// <summary>判断是否满足Is Recording_Requires Matching Session Path And Enabled Recording条件。</summary>
    [Fact]
    public async Task IsRecording_RequiresMatchingSessionPathAndEnabledRecording()
    {
        // directory：本次使用的目录。
        var directory = Path.GetFullPath(Path.Combine("recordings", "session"));
        // template：保存template值。
        var template = directory.Replace('\\', '/') + "/%path/segment";
        async Task<bool> Check(bool record, string path)
        {
            // http：保存http值。
            using var http = new HttpClient(new PathConfigHandler(JsonSerializer.Serialize(new { record, recordPath = path })));
            return await CreateClient(http).IsRecordingAsync(Guid.NewGuid(), directory, CancellationToken.None);
        }

        Assert.True(await Check(true, template));
        Assert.False(await Check(false, template));
        Assert.False(await Check(true, directory.Replace('\\', '/') + "-other/%path/segment"));

        // invalid：保存invalid值。
        using var invalid = new HttpClient(new PathConfigHandler("{}"));
        await Assert.ThrowsAsync<CameraUnavailableException>(
            () => CreateClient(invalid).IsRecordingAsync(Guid.NewGuid(), directory, CancellationToken.None));
    }

    /// <summary>设置Path_Reports Management Api Failure。</summary>
    [Fact]
    public async Task SetPath_ReportsManagementApiFailure()
    {
        // http：保存http值。
        using var http = new HttpClient(new RecordingHandler([], HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable));
        // client：远程通信客户端。
        var client = CreateClient(http);

        await Assert.ThrowsAsync<CameraUnavailableException>(() => client.SetPathAsync(
            Guid.NewGuid(),
            "rtsp://camera.example.com:554/live",
            string.Empty,
            string.Empty,
            CancellationToken.None));
    }

    /// <summary>未配置 WebRTC 地址时固定回退到本机回环，不受请求 Host 头影响。</summary>
    [Fact]
    public void GetWebRtcUrl_UsesLoopbackWhenUnconfigured()
    {
        using var http = new HttpClient(new RecordingHandler([]));
        var roomId = Guid.NewGuid();

        Assert.Equal(
            $"http://127.0.0.1:8889/room-{roomId:N}",
            CreateClient(http).GetWebRtcUrl(roomId));
    }

    /// <summary>关闭 WHEP 会话时拒绝非配置的 MediaMTX 主机，避免被诱导发送 DELETE 请求。</summary>
    [Fact]
    public async Task CloseWhepSession_RejectsForeignHostWithoutSendingRequest()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var http = new HttpClient(new RecordingHandler(requests));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MediaMtxApiUrl"] = "http://127.0.0.1:9997",
                ["Camera:MediaMtxWebRtcUrl"] = "http://mediamtx.test:8889"
            })
            .Build();
        var client = new MediaMtxClient(http, configuration);

        Assert.False(await client.CloseWhepSessionAsync(
            new Uri("http://127.0.0.1:9997/v3/config/paths/delete/room-x"), CancellationToken.None));
        Assert.Empty(requests);
    }

    /// <summary>创建Client。</summary>
    private static MediaMtxClient CreateClient(HttpClient http)
    {
        // configuration：保存configuration值。
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MediaMtxApiUrl"] = "http://127.0.0.1:9997"
            })
            .Build();
        return new MediaMtxClient(http, configuration);
    }

    /// <summary>表示Recording Handler相关的数据和职责。</summary>
    /// <summary>执行Recording Handler的具体处理。</summary>
    private sealed class RecordingHandler(
        List<(HttpMethod Method, string Path, string? Body)> requests,
        // firstStatus：first Status状态值。
        HttpStatusCode firstStatus = HttpStatusCode.NotFound,
        // nextStatus：next Status状态值。
        HttpStatusCode nextStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        /// <summary>保存所属实例的request Count状态。</summary>
        private int _requestCount;

        /// <summary>发送Send并处理远端响应。</summary>
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            // body：保存body值。
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            // status：本次操作的状态码或状态值。
            var status = _requestCount++ == 0 ? firstStatus : nextStatus;
            return new HttpResponseMessage(status);
        }
    }

    /// <summary>表示Failing Handler相关的数据和职责。</summary>
    private sealed class FailingHandler : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new HttpRequestException("Connection failed");
        }
    }

    /// <summary>表示Path Config Handler相关的数据和职责。</summary>
    /// <summary>执行Path Config Handler的具体处理。</summary>
    private sealed class PathConfigHandler(string body) : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }

    /// <summary>表示Version Handler相关的数据和职责。</summary>
    /// <summary>执行Version Handler的具体处理。</summary>
    private sealed class VersionHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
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

    /// <summary>表示Timeout Handler相关的数据和职责。</summary>
    private sealed class TimeoutHandler : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The delay should only end on cancellation.");
        }
    }
}
