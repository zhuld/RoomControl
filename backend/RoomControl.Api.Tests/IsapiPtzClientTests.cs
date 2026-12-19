using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Contracts;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Tests;

public sealed class IsapiPtzClientTests
{
    private const string Capabilities = """
        <PTZChanelCap xmlns="http://www.hikvision.com/ver20/XMLSchema">
          <ContinuousPanTiltSpace><XRange><Min>-100</Min><Max>100</Max></XRange></ContinuousPanTiltSpace>
        </PTZChanelCap>
        """;
    private const string Ok = "<ResponseStatus><statusCode>1</statusCode></ResponseStatus>";

    [Fact]
    public async Task Fallback_UsesRtspChannelAndDigestForIsapiMovementAndStop()
    {
        var commands = new List<(string Path, string Body)>();
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        using var isapi = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            if (request.Headers.Authorization is null)
            {
                var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                unauthorized.Headers.WwwAuthenticate.ParseAdd("Digest realm=\"camera\", nonce=\"abc\", qop=\"auth\"");
                return unauthorized;
            }
            Assert.Equal("Digest", request.Headers.Authorization.Scheme);
            Assert.Contains($"uri=\"{request.RequestUri!.PathAndQuery}\"", request.Headers.Authorization.Parameter);
            if (request.Method == HttpMethod.Get) return Xml(Capabilities);
            commands.Add((request.RequestUri.AbsolutePath, await request.Content!.ReadAsStringAsync(token)));
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(30));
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

    [Fact]
    public async Task MoveAsync_StopsWithoutPreviousMovement()
    {
        string? path = null;
        string? body = null;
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

    [Fact]
    public async Task SupportsPtzAsync_RequiresAdvertisedMovementRange()
    {
        using var client = new IsapiPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<PTZChannelCap><ContinuousZoomSpace><ZRange min=\"0\" max=\"0\" /></ContinuousZoomSpace></PTZChannelCap>"))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        Assert.False(await client.SupportsPtzAsync("192.168.1.64", 1, "", "", CancellationToken.None));
    }

    [Fact]
    public async Task Fallback_UsesIsapiWhenOnvifReportsNoPtz()
    {
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<Envelope><Capabilities /></Envelope>"))));
        using var isapi = new IsapiPtzClient(new StubHandler((_, _) => Task.FromResult(Xml(Capabilities))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        Assert.True(await client.SupportsPtzAsync("192.168.1.64", "", 1, "", "", CancellationToken.None));
    }

    [Fact]
    public async Task MissingIsapiAndOnvifPtz_ReturnsUnsupported()
    {
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<Envelope><Capabilities /></Envelope>"))));
        using var isapi = new IsapiPtzClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        Assert.False(await client.SupportsPtzAsync("192.168.1.64", "", 1, "", "", CancellationToken.None));
    }

    [Fact]
    public async Task MoveAsync_StopsAfterTimeoutAndReportsCameraErrors()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (body.Root!.Element("zoom")!.Value == "0") stopped.TrySetResult();
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromMilliseconds(30));
        await client.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.ZoomIn, true, CancellationToken.None);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));

        using var rejecting = new IsapiPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<ResponseStatus><statusCode>4</statusCode></ResponseStatus>"))),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<CameraUnavailableException>(() =>
            rejecting.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.Up, false, CancellationToken.None));
    }

    [Fact]
    public async Task OnvifSupport_TakesPrecedenceOverIsapi()
    {
        using var onvif = new OnvifPtzClient(new StubHandler((request, _) =>
            Task.FromResult(Xml(request.RequestUri!.AbsolutePath == "/onvif/device_service"
                ? "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>"
                : "<Envelope><Profiles token=\"one\"><PTZConfiguration /></Profiles></Envelope>"))));
        using var isapi = new IsapiPtzClient(new StubHandler((_, _) =>
            throw new InvalidOperationException("ISAPI must not be called")),
            NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        Assert.True(await client.SupportsPtzAsync("192.168.1.64", "", 1, "", "", CancellationToken.None));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task PresetAsync_UsesIsapiChannelAndSavesThenRecalls(int presetId)
    {
        var commands = new List<(string Path, string Body)>();
        using var onvif = new OnvifPtzClient(new StubHandler((_, _) =>
            Task.FromResult(Xml("<Envelope><Capabilities /></Envelope>"))));
        using var isapi = new IsapiPtzClient(new StubHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return Xml(Capabilities);
            commands.Add((request.RequestUri!.AbsolutePath,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(token)));
            return Xml(Ok);
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromSeconds(1));
        var client = new CameraPtzClient(onvif, isapi, NullLogger<CameraPtzClient>.Instance);
        await client.PresetAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", presetId, true, CancellationToken.None);
        await client.PresetAsync("192.168.1.64", "rtsp://192.168.1.64/Streaming/Channels/202",
            1, "admin", "secret", presetId, false, CancellationToken.None);
        Assert.Equal($"/ISAPI/PTZCtrl/channels/2/presets/{presetId}", commands[0].Path);
        Assert.Equal(presetId.ToString(), XDocument.Parse(commands[0].Body).Root!.Element("id")!.Value);
        Assert.Equal($"/ISAPI/PTZCtrl/channels/2/presets/{presetId}/goto", commands[1].Path);
        Assert.Empty(commands[1].Body);
    }

    [Fact]
    public async Task PresetAsync_StopsMovementBeforeRecallAndCancelsDelayedStop()
    {
        var commands = new List<string>();
        using var isapi = new IsapiPtzClient(new StubHandler((request, _) =>
        {
            commands.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Xml(Ok));
        }), NullLogger<IsapiPtzClient>.Instance, TimeSpan.FromMilliseconds(100));
        await isapi.MoveAsync("192.168.1.64", 1, "", "", CameraPtzDirection.Up, true, CancellationToken.None);
        await isapi.PresetAsync("192.168.1.64", 1, "", "", 1, false, CancellationToken.None);
        await Task.Delay(250);
        Assert.Equal(new[]
        {
            "/ISAPI/PTZCtrl/channels/1/continuous",
            "/ISAPI/PTZCtrl/channels/1/continuous",
            "/ISAPI/PTZCtrl/channels/1/presets/1/goto"
        }, commands);
    }

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/xml")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }
}
