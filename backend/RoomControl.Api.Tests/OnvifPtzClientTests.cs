using System.Net;
using System.Text;
using System.Xml.Linq;
using RoomControl.Api.Contracts;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Tests;

/// <summary>验证 ONVIF 服务发现、连续移动/停止 SOAP 内容与远端服务地址校验。</summary>
public sealed class OnvifPtzClientTests
{
    [Fact]
    public async Task MoveAsync_SendsOnvifContinuousMoveAndStopWithDigestUsernameToken()
    {
        var requests = new List<(string Path, string Body)>();
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, body));
            var responseBody = path switch
            {
                "/onvif/device_service" => """
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
                      <s:Body><tds:GetCapabilitiesResponse><tds:Capabilities>
                        <tds:Media><tds:XAddr>http://192.168.1.64/onvif/media_service</tds:XAddr></tds:Media>
                        <tds:PTZ><tds:XAddr>http://192.168.1.64/onvif/ptz_service</tds:XAddr></tds:PTZ>
                      </tds:Capabilities></tds:GetCapabilitiesResponse></s:Body>
                    </s:Envelope>
                    """,
                "/onvif/media_service" => """
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:trt="http://www.onvif.org/ver10/media/wsdl">
                      <s:Body><trt:GetProfilesResponse><trt:Profiles token="profile-1">
                        <trt:PTZConfiguration token="ptz-1" />
                      </trt:Profiles></trt:GetProfilesResponse></s:Body>
                    </s:Envelope>
                    """,
                _ => """
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope">
                      <s:Body><Response /></s:Body>
                    </s:Envelope>
                    """
            };
            return SoapResponse(responseBody);
        }));

        Assert.True(await client.SupportsPtzAsync(
            "192.168.1.64", "camera-admin", "secret", CancellationToken.None));
        await client.MoveAsync(
            "192.168.1.64", "camera-admin", "secret", CameraPtzDirection.Up, moving: true, CancellationToken.None);
        await client.MoveAsync(
            "192.168.1.64", "camera-admin", "secret", CameraPtzDirection.Up, moving: false, CancellationToken.None);

        Assert.Equal(4, requests.Count);
        var move = XDocument.Parse(requests[2].Body);
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "ContinuousMove");
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "ProfileToken" && element.Value == "profile-1");
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "Timeout" && element.Value == "PT5S");
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "Username" && element.Value == "camera-admin");
        Assert.DoesNotContain("secret", requests[2].Body);
        var stop = XDocument.Parse(requests[3].Body);
        Assert.Contains(stop.Descendants(), element => element.Name.LocalName == "Stop");
        Assert.Contains(stop.Descendants(), element => element.Name.LocalName == "PanTilt" && element.Value == "true");
        Assert.Contains(stop.Descendants(), element => element.Name.LocalName == "Zoom" && element.Value == "true");
    }

    [Fact]
    public async Task SupportsPtzAsync_ReturnsFalseWhenNoMediaProfileHasPtzConfiguration()
    {
        var callCount = 0;
        using var client = new OnvifPtzClient(new StubHandler((request, _) =>
        {
            callCount++;
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/onvif/device_service" => """
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
                      <s:Body><tds:GetCapabilitiesResponse><tds:Capabilities>
                        <tds:Media><tds:XAddr>http://192.168.1.64/onvif/media_service</tds:XAddr></tds:Media>
                        <tds:PTZ><tds:XAddr>http://192.168.1.64/onvif/ptz_service</tds:XAddr></tds:PTZ>
                      </tds:Capabilities></tds:GetCapabilitiesResponse></s:Body>
                    </s:Envelope>
                    """,
                _ => """
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:trt="http://www.onvif.org/ver10/media/wsdl">
                      <s:Body><trt:GetProfilesResponse><trt:Profiles token="profile-1" /></trt:GetProfilesResponse></s:Body>
                    </s:Envelope>
                    """
            };
            return Task.FromResult(SoapResponse(response));
        }));

        var supportsPtz = await client.SupportsPtzAsync(
            "192.168.1.64", "", "", CancellationToken.None);

        Assert.False(supportsPtz);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task MoveAsync_RejectsCapabilitiesPointingToDifferentHost()
    {
        var callCount = 0;
        using var client = new OnvifPtzClient(new StubHandler((request, _) =>
        {
            callCount++;
            var response = """
                <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
                  <s:Body><tds:GetCapabilitiesResponse><tds:Capabilities>
                    <tds:Media><tds:XAddr>http://example.org/onvif/media_service</tds:XAddr></tds:Media>
                    <tds:PTZ><tds:XAddr>http://192.168.1.64/onvif/ptz_service</tds:XAddr></tds:PTZ>
                  </tds:Capabilities></tds:GetCapabilitiesResponse></s:Body>
                </s:Envelope>
                """;
            return Task.FromResult(SoapResponse(response));
        }));

        await Assert.ThrowsAsync<CameraUnavailableException>(() => client.MoveAsync(
            "192.168.1.64", "", "", CameraPtzDirection.Left, moving: true, CancellationToken.None));

        Assert.Equal(1, callCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task PresetAsync_UsesStoredOpaqueTokenForRecallAndOverwrite(int presetId)
    {
        var commands = new List<XDocument>();
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            var document = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            commands.Add(document);
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/onvif/device_service" => "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>",
                "/media" => "<Envelope><Profiles token=\"profile\"><PTZConfiguration /></Profiles></Envelope>",
                _ when document.Descendants().Any(element => element.Name.LocalName == "GetPresets") =>
                    $"<Envelope><GetPresetsResponse><Preset token=\"opaque-token\"><Name>RoomControl {presetId}</Name></Preset></GetPresetsResponse></Envelope>",
                _ when document.Descendants().Any(element => element.Name.LocalName == "SetPreset") =>
                    "<Envelope><SetPresetResponse><PresetToken>opaque-token</PresetToken></SetPresetResponse></Envelope>",
                _ => "<Envelope><GotoPresetResponse /></Envelope>"
            };
            return SoapResponse(response);
        }));

        await client.PresetAsync("192.168.1.64", "", "", presetId, false, CancellationToken.None);
        await client.PresetAsync("192.168.1.64", "", "", presetId, true, CancellationToken.None);

        var recall = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "GotoPreset"));
        var save = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "SetPreset"));
        Assert.Contains(recall.Descendants(), e => e.Name.LocalName == "PresetToken" && e.Value == "opaque-token");
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetToken" && e.Value == "opaque-token");
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetName" && e.Value == $"RoomControl {presetId}");
    }

    [Fact]
    public async Task PresetAsync_CreatesMissingSlotAndRejectsMissingRecall()
    {
        var commands = new List<XDocument>();
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            var document = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            commands.Add(document);
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/onvif/device_service" => "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>",
                "/media" => "<Envelope><Profiles token=\"profile\"><PTZConfiguration /></Profiles></Envelope>",
                _ when document.Descendants().Any(e => e.Name.LocalName == "GetPresets") =>
                    "<Envelope><GetPresetsResponse /></Envelope>",
                _ => "<Envelope><SetPresetResponse><PresetToken>new-token</PresetToken></SetPresetResponse></Envelope>"
            };
            return SoapResponse(response);
        }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.PresetAsync("192.168.1.64", "", "", 4, false, CancellationToken.None));
        await client.PresetAsync("192.168.1.64", "", "", 4, true, CancellationToken.None);
        var save = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "SetPreset"));
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetName" && e.Value == "RoomControl 4");
        Assert.DoesNotContain(save.Descendants(), e => e.Name.LocalName == "PresetToken");
    }

    [Fact]
    public async Task PresetAsync_RejectsAmbiguousNamesWithoutOverwriting()
    {
        var writes = 0;
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            var document = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/onvif/device_service" => "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>",
                "/media" => "<Envelope><Profiles token=\"profile\"><PTZConfiguration /></Profiles></Envelope>",
                _ => "<Envelope><GetPresetsResponse><Preset token=\"a\"><Name>RoomControl 1</Name></Preset><Preset token=\"b\"><Name>RoomControl 1</Name></Preset></GetPresetsResponse></Envelope>"
            };
            if (document.Descendants().Any(e => e.Name.LocalName == "SetPreset")) writes++;
            return SoapResponse(response);
        }));
        await Assert.ThrowsAsync<CameraUnavailableException>(() =>
            client.PresetAsync("192.168.1.64", "", "", 1, true, CancellationToken.None));
        Assert.Equal(0, writes);
    }

    private static HttpResponseMessage SoapResponse(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/soap+xml")
    };

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
