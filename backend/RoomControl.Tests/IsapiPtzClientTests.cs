using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Contracts;
using RoomControl.Api.Integrations;

namespace RoomControl.Tests;

/// <summary>验证Isapi Ptz Client Tests相关行为及约束。</summary>
public sealed class IsapiPtzClientTests
{
    [Fact]
    public async Task MoveAsync_UsesHttpsByDefaultAndAllowsExplicitHttpCompatibility()
    {
        string? secureScheme = null;
        using var secure = new IsapiPtzClient(new StubHandler((request, _) =>
        {
            secureScheme = request.RequestUri!.Scheme;
            return Task.FromResult(Xml(Ok));
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1), allowInsecureHttp: false);

        await secure.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.Up, false, CancellationToken.None);
        Assert.Equal("https", secureScheme);

        string? compatScheme = null;
        using var compat = new IsapiPtzClient(new StubHandler((request, _) =>
        {
            compatScheme = request.RequestUri!.Scheme;
            return Task.FromResult(Xml(Ok));
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1), allowInsecureHttp: true);

        await compat.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.Up, false, CancellationToken.None);
        Assert.Equal("http", compatScheme);
    }

    /// <summary>保存用于Capabilities的类型级状态。</summary>
    private const string Capabilities = """
        <PTZChanelCap xmlns="http://www.hikvision.com/ver20/XMLSchema">
          <ContinuousPanTiltSpace><XRange><Min>-100</Min><Max>100</Max></XRange></ContinuousPanTiltSpace>
        </PTZChanelCap>
        """;
    /// <summary>编译时常量；初始化值为 "<ResponseStatus><statusCode>1</statusCode></ResponseStatus>"。</summary>
    private const string Ok = "<ResponseStatus><statusCode>1</statusCode></ResponseStatus>";

    /// <summary>执行Fallback_Uses Rtsp Channel And Digest For Isapi Movement And Stop的具体处理。</summary>
    [Fact]
    public async Task Fallback_UsesRtspChannelAndDigestForIsapiMovementAndStop()
    {
        // commands：保存commands值。
        var commands = new List<(string Path, string Body)>();
        // onvif：保存onvif值。
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        // isapi：保存isapi值。
        using var isapi = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            if (request.Headers.Authorization is null)
            {
                // unauthorized：保存unauthorized值。
                var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                unauthorized.Headers.WwwAuthenticate.ParseAdd("Digest realm=\"camera\", nonce=\"abc\", qop=\"auth\"");
                // unauthorized：保存unauthorized值。
                return unauthorized;
            }
            Assert.Equal("Digest", request.Headers.Authorization.Scheme);
            Assert.Contains($"uri=\"{request.RequestUri!.PathAndQuery}\"", request.Headers.Authorization.Parameter);
            if (request.Method == HttpMethod.Get) return Xml(Capabilities);
            commands.Add((request.RequestUri.AbsolutePath, await request.Content!.ReadAsStringAsync(token)));
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(30));
        // client：新创建的 远程通信客户端。
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);

        Assert.True(await client.SupportsPtzAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", CancellationToken.None));
        await client.MoveAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", CameraPtzDirection.Left, true, CancellationToken.None);
        await client.MoveAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", CameraPtzDirection.Left, false, CancellationToken.None);

        Assert.Equal(2, commands.Count);
        Assert.All(commands, command => Assert.Equal("/ISAPI/PTZCtrl/channels/2/continuous", command.Path));
        Assert.Equal("-50", XDocument.Parse(commands[0].Body).Root!.Element("pan")!.Value);
        Assert.All(XDocument.Parse(commands[1].Body).Root!.Elements(), element => Assert.Equal("0", element.Value));
    }

    /// <summary>执行移动Async_Stops Without Previous Movement处理。</summary>
    [Fact]
    public async Task MoveAsync_StopsWithoutPreviousMovement()
    {
        // path：文件或资源的完整路径。
        string? path = null;
        // body：保存body值。
        string? body = null;
        // client：新创建的 远程通信客户端。
        using var client = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            path = request.RequestUri!.AbsolutePath;
            body = await request.Content!.ReadAsStringAsync(token);
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));

        await client.MoveAsync("192.168.1.64", 2, "", "", CameraPtzDirection.Up, false, CancellationToken.None);

        Assert.Equal("/ISAPI/PTZCtrl/channels/2/continuous", path);
        Assert.All(XDocument.Parse(body!).Root!.Elements(), element => Assert.Equal("0", element.Value));
    }

    /// <summary>判断是否支持Ptz Async_Requires Advertised Movement Range。</summary>
    [Fact]
    public async Task SupportsPtzAsync_RequiresAdvertisedMovementRange()
    {
        // client：新创建的 远程通信客户端。
        using var client = new IsapiPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<PTZChannelCap><ContinuousZoomSpace><ZRange min=\"0\" max=\"0\" /></ContinuousZoomSpace></PTZChannelCap>"))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        Assert.False(await client.SupportsPtzAsync("192.168.1.64", 1, "", "", CancellationToken.None));
    }

    /// <summary>执行Fallback_Uses Isapi When Onvif Reports No Ptz的具体处理。</summary>
    [Fact]
    public async Task Fallback_UsesIsapiWhenOnvifReportsNoPtz()
    {
        // onvif：保存onvif值。
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<Envelope><Capabilities /></Envelope>"))));
        // isapi：保存isapi值。
        using var isapi = new IsapiPtzClient(new StubHandler((_, _) => Task.FromResult(Xml(Capabilities))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        // client：新创建的 远程通信客户端。
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        Assert.True(await client.SupportsPtzAsync("192.168.1.64", "", 1, "", "", CancellationToken.None));
    }

    /// <summary>执行Missing Isapi And Onvif Ptz_Returns Unsupported的具体处理。</summary>
    [Fact]
    public async Task MissingIsapiAndOnvifPtz_ReturnsUnsupported()
    {
        // onvif：保存onvif值。
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<Envelope><Capabilities /></Envelope>"))));
        // isapi：保存isapi值。
        using var isapi = new IsapiPtzClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        // client：新创建的 远程通信客户端。
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        Assert.False(await client.SupportsPtzAsync("192.168.1.64", "", 1, "", "", CancellationToken.None));
    }

    /// <summary>执行移动Async_Stops After Timeout And Reports Camera Errors处理。</summary>
    [Fact]
    public async Task MoveAsync_StopsAfterTimeoutAndReportsCameraErrors()
    {
        // stopped：保存stopped值。
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // client：新创建的 远程通信客户端。
        using var client = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            // body：保存body值。
            var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (body.Root!.Element("zoom")!.Value == "0") stopped.TrySetResult();
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromMilliseconds(30));
        await client.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.ZoomIn, true, CancellationToken.None);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // rejecting：保存rejecting值。
        using var rejecting = new IsapiPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<ResponseStatus><statusCode>4</statusCode></ResponseStatus>"))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<CameraUnavailableException>(() =>
            rejecting.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.Up, false, CancellationToken.None));
    }

    /// <summary>处理Onvif Support_Takes Precedence Over Isapi事件并执行相应副作用。</summary>
    [Fact]
    public async Task OnvifSupport_TakesPrecedenceOverIsapi()
    {
        // onvif：保存onvif值。
        using var onvif = new OnvifPtzClient(new StubHandler((request, _) =>
            Task.FromResult(Xml(request.RequestUri!.AbsolutePath == "/onvif/device_service"
                ? "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>"
                : "<Envelope><Profiles token=\"one\"><PTZConfiguration /></Profiles></Envelope>"))));
        // isapi：保存isapi值。
        using var isapi = new IsapiPtzClient(new StubHandler((_, _) =>
            throw new InvalidOperationException("ISAPI must not be called")),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        // client：新创建的 远程通信客户端。
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        Assert.True(await client.SupportsPtzAsync("192.168.1.64", "", 1, "", "", CancellationToken.None));
    }

    [Theory]
    [InlineData(3)]
    /// <summary>执行Preset Async_Uses Isapi Channel And Saves Then Recalls的具体处理。</summary>
    [InlineData(5)]
    /// <summary>执行Preset Async_Uses Isapi Channel And Saves Then Recalls的具体处理。</summary>
    [InlineData(6)]
    public async Task PresetAsync_UsesIsapiChannelAndSavesThenRecalls(int presetId)
    {
        // commands：保存commands值。
        var commands = new List<(string Path, string Body)>();
        // onvif：保存onvif值。
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<Envelope><Capabilities /></Envelope>"))));
        // isapi：保存isapi值。
        using var isapi = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return Xml(Capabilities);
            commands.Add((request.RequestUri!.AbsolutePath,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(token)));
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        // client：新创建的 远程通信客户端。
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        await client.PresetAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", "A101", presetId, true, CancellationToken.None);
        await client.PresetAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", "A101", presetId, false, CancellationToken.None);
        Assert.Equal($"/ISAPI/PTZCtrl/channels/2/presets/{presetId}", commands[0].Path);
        Assert.Equal(presetId.ToString(), XDocument.Parse(commands[0].Body).Root!.Element("id")!.Value);
        Assert.Equal($"A101 {presetId}", XDocument.Parse(commands[0].Body).Root!.Element("presetName")!.Value);
        Assert.Equal($"/ISAPI/PTZCtrl/channels/2/presets/{presetId}/goto", commands[1].Path);
        Assert.Empty(commands[1].Body);
    }

    /// <summary>执行Preset Async_Stops Movement Before Recall And Cancels Delayed Stop的具体处理。</summary>
    [Fact]
    public async Task PresetAsync_StopsMovementBeforeRecallAndCancelsDelayedStop()
    {
        // commands：保存commands值。
        var commands = new List<string>();
        // isapi：保存isapi值。
        using var isapi = new IsapiPtzClient(new StubHandler((request, _) =>
        {
            commands.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Xml(Ok));
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromMilliseconds(100));
        await isapi.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.Up, true, CancellationToken.None);
        await isapi.PresetAsync("192.168.1.64", 1, "", "", "A101", 1, false, CancellationToken.None);
        await Task.Delay(250);
        Assert.Equal(new[]
        {
            "/ISAPI/PTZCtrl/channels/1/continuous",
            "/ISAPI/PTZCtrl/channels/1/continuous",
            "/ISAPI/PTZCtrl/channels/1/presets/1/goto"
        }, commands);
    }

    /// <summary>执行Xml的具体处理。</summary>
    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/xml")
    };

    /// <summary>表示Stub Handler相关的数据和职责。</summary>
    /// <summary>执行Stub Handler的具体处理。</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }
}
