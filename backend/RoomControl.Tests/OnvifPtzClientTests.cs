using System.Net;
using System.Text;
using System.Xml.Linq;
using RoomControl.Api.Contracts;
using RoomControl.Api.Integrations;

namespace RoomControl.Tests;

/// <summary>验证 ONVIF 服务发现、连续移动/停止 SOAP 内容与远端服务地址校验。</summary>
public sealed class OnvifPtzClientTests
{
    /// <summary>执行移动Async_Sends Onvif Continuous Move And Stop With Digest Username Token处理。</summary>
    [Fact]
    public async Task MoveAsync_SendsOnvifContinuousMoveAndStopWithDigestUsernameToken()
    {
        // requests：保存requests值。
        var requests = new List<(string Path, string Body)>();
        // client：新创建的 远程通信客户端。
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            // body：保存body值。
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            // path：文件或资源的完整路径。
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, body));
            // responseBody：保存response Body值。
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
        // move：保存move值。
        var move = XDocument.Parse(requests[2].Body);
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "ContinuousMove");
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "ProfileToken" && element.Value == "profile-1");
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "Timeout" && element.Value == "PT5S");
        Assert.Contains(move.Descendants(), element => element.Name.LocalName == "Username" && element.Value == "camera-admin");
        Assert.DoesNotContain("secret", requests[2].Body);
        // stop：保存stop值。
        var stop = XDocument.Parse(requests[3].Body);
        Assert.Contains(stop.Descendants(), element => element.Name.LocalName == "Stop");
        Assert.Contains(stop.Descendants(), element => element.Name.LocalName == "PanTilt" && element.Value == "true");
        Assert.Contains(stop.Descendants(), element => element.Name.LocalName == "Zoom" && element.Value == "true");
    }

    /// <summary>判断是否支持Ptz Async_Returns False When No Media Profile Has Ptz Configuration。</summary>
    [Fact]
    public async Task SupportsPtzAsync_ReturnsFalseWhenNoMediaProfileHasPtzConfiguration()
    {
        // callCount：call Count数量。
        var callCount = 0;
        // client：新创建的 远程通信客户端。
        using var client = new OnvifPtzClient(new StubHandler((request, _) =>
        {
            callCount++;
            // response：远端或方法返回的响应对象。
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

        // supportsPtz：保存supports Ptz值。
        var supportsPtz = await client.SupportsPtzAsync(
            "192.168.1.64", "", "", CancellationToken.None);

        Assert.False(supportsPtz);
        Assert.Equal(2, callCount);
    }

    /// <summary>执行移动Async_Rejects Capabilities Pointing To Different Host处理。</summary>
    [Fact]
    public async Task MoveAsync_RejectsCapabilitiesPointingToDifferentHost()
    {
        // callCount：call Count数量。
        var callCount = 0;
        // client：新创建的 远程通信客户端。
        using var client = new OnvifPtzClient(new StubHandler((request, _) =>
        {
            callCount++;
            // response：远端或方法返回的响应对象。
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

    [Fact]
    public async Task SupportsPtzAsync_RejectsHttpEndpointUnlessExplicitlyAllowed()
    {
        using var rejecting = new OnvifPtzClient(new StubHandler((request, _) =>
            Task.FromResult(SoapResponse("""
                <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
                  <s:Body><tds:GetCapabilitiesResponse><tds:Capabilities>
                    <tds:Media><tds:XAddr>http://192.168.1.64/onvif/media_service</tds:XAddr></tds:Media>
                    <tds:PTZ><tds:XAddr>http://192.168.1.64/onvif/ptz_service</tds:XAddr></tds:PTZ>
                  </tds:Capabilities></tds:GetCapabilitiesResponse></s:Body>
                </s:Envelope>
                """))), allowInsecureHttp: false);

        await Assert.ThrowsAsync<CameraUnavailableException>(() =>
            rejecting.SupportsPtzAsync("192.168.1.64", "", "", CancellationToken.None));

        using var compat = new OnvifPtzClient(new StubHandler((request, _) =>
        {
            Assert.Equal("http", request.RequestUri!.Scheme);
            var response = request.RequestUri.AbsolutePath switch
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
                    <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope">
                      <s:Body><Profiles token="profile"><PTZConfiguration /></Profiles></s:Body>
                    </s:Envelope>
                    """
            };
            return Task.FromResult(SoapResponse(response));
        }), allowInsecureHttp: true);

        Assert.True(await compat.SupportsPtzAsync("192.168.1.64", "", "", CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    /// <summary>执行Preset Async_Uses Stored Opaque Token For Recall And Overwrite的具体处理。</summary>
    [InlineData(5)]
    /// <summary>执行Preset Async_Uses Stored Opaque Token For Recall And Overwrite的具体处理。</summary>
    [InlineData(6)]
    public async Task PresetAsync_UsesStoredOpaqueTokenForRecallAndOverwrite(int presetId)
    {
        // commands：保存commands值。
        var commands = new List<XDocument>();
        // client：新创建的 远程通信客户端。
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            // document：已解析的结构化文档。
            var document = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            commands.Add(document);
            // response：远端或方法返回的响应对象。
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/onvif/device_service" => "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>",
                "/media" => "<Envelope><Profiles token=\"profile\"><PTZConfiguration /></Profiles></Envelope>",
                _ when document.Descendants().Any(element => element.Name.LocalName == "GetPresets") =>
                    $"<Envelope><GetPresetsResponse><Preset token=\"opaque-token\"><Name>A101 {presetId}</Name></Preset></GetPresetsResponse></Envelope>",
                _ when document.Descendants().Any(element => element.Name.LocalName == "SetPreset") =>
                    "<Envelope><SetPresetResponse><PresetToken>opaque-token</PresetToken></SetPresetResponse></Envelope>",
                _ => "<Envelope><GotoPresetResponse /></Envelope>"
            };
            return SoapResponse(response);
        }));

        await client.PresetAsync("192.168.1.64", "", "", "A101", presetId, false, CancellationToken.None);
        await client.PresetAsync("192.168.1.64", "", "", "A101", presetId, true, CancellationToken.None);

        // recall：保存recall值。
        var recall = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "GotoPreset"));
        // save：保存save值。
        var save = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "SetPreset"));
        Assert.Contains(recall.Descendants(), e => e.Name.LocalName == "PresetToken" && e.Value == "opaque-token");
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetToken" && e.Value == "opaque-token");
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetName" && e.Value == $"A101 {presetId}");
    }

    [Theory]
    [InlineData("RoomControl 4", "opaque-token")]
    [InlineData("其他预置位", "4")]
    public async Task PresetAsync_DoesNotMatchLegacyNameOrNumericToken(string name, string token)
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
                    $"<Envelope><GetPresetsResponse><Preset token=\"{token}\"><Name>{name}</Name></Preset></GetPresetsResponse></Envelope>",
                _ => "<Envelope><SetPresetResponse><PresetToken>new-token</PresetToken></SetPresetResponse></Envelope>"
            };
            return SoapResponse(response);
        }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.PresetAsync("192.168.1.64", "", "", "A101", 4, false, CancellationToken.None));
        Assert.DoesNotContain(commands, document => document.Descendants().Any(e => e.Name.LocalName == "GotoPreset"));

        await client.PresetAsync("192.168.1.64", "", "", "A101", 4, true, CancellationToken.None);
        var save = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "SetPreset"));
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetName" && e.Value == "A101 4");
        Assert.DoesNotContain(save.Descendants(), e => e.Name.LocalName == "PresetToken");
    }

    /// <summary>执行Preset Async_Creates Missing Slot And Rejects Missing Recall的具体处理。</summary>
    [Fact]
    public async Task PresetAsync_CreatesMissingSlotAndRejectsMissingRecall()
    {
        // commands：保存commands值。
        var commands = new List<XDocument>();
        // client：新创建的 远程通信客户端。
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            // document：已解析的结构化文档。
            var document = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            commands.Add(document);
            // response：远端或方法返回的响应对象。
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
            client.PresetAsync("192.168.1.64", "", "", "A101", 4, false, CancellationToken.None));
        await client.PresetAsync("192.168.1.64", "", "", "A101", 4, true, CancellationToken.None);
        // save：保存save值。
        var save = commands.Single(document => document.Descendants().Any(e => e.Name.LocalName == "SetPreset"));
        Assert.Contains(save.Descendants(), e => e.Name.LocalName == "PresetName" && e.Value == "A101 4");
        Assert.DoesNotContain(save.Descendants(), e => e.Name.LocalName == "PresetToken");
    }

    /// <summary>执行Preset Async_Rejects Ambiguous Names Without Overwriting的具体处理。</summary>
    [Fact]
    public async Task PresetAsync_RejectsAmbiguousNamesWithoutOverwriting()
    {
        // writes：保存writes值。
        var writes = 0;
        // client：新创建的 远程通信客户端。
        using var client = new OnvifPtzClient(new StubHandler(async (request, cancellationToken) =>
        {
            // document：已解析的结构化文档。
            var document = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            // response：远端或方法返回的响应对象。
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/onvif/device_service" => "<Envelope><Media><XAddr>http://192.168.1.64/media</XAddr></Media><PTZ><XAddr>http://192.168.1.64/ptz</XAddr></PTZ></Envelope>",
                "/media" => "<Envelope><Profiles token=\"profile\"><PTZConfiguration /></Profiles></Envelope>",
                _ => "<Envelope><GetPresetsResponse><Preset token=\"a\"><Name>A101 1</Name></Preset><Preset token=\"b\"><Name>A101 1</Name></Preset></GetPresetsResponse></Envelope>"
            };
            if (document.Descendants().Any(e => e.Name.LocalName == "SetPreset")) writes++;
            return SoapResponse(response);
        }));
        await Assert.ThrowsAsync<CameraUnavailableException>(() =>
            client.PresetAsync("192.168.1.64", "", "", "A101", 1, true, CancellationToken.None));
        Assert.Equal(0, writes);
    }

    /// <summary>表示Soap Response对应的数据。</summary>
    private static HttpResponseMessage SoapResponse(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/soap+xml")
    };

    /// <summary>表示Stub Handler相关的数据和职责。</summary>
    /// <summary>执行Stub Handler的具体处理。</summary>
    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        /// <summary>发送Send并处理远端响应。</summary>
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
