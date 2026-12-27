using System.Net;
using System.Net.Http.Json;
using System.Text;
using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

public sealed class InternalHttpSignatureTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task SignRequest_SendsSignatureWithoutExposingSharedKey()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:5092/internal/media/v1/command")
        {
            Content = JsonContent.Create(new { operation = "status" })
        };

        var nonce = await InternalHttpSignature.SignRequestAsync(request, Key, CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(nonce));
        Assert.True(request.Headers.Contains(InternalHttpSignature.TimestampHeader));
        Assert.True(request.Headers.Contains(InternalHttpSignature.NonceHeader));
        Assert.True(request.Headers.Contains(InternalHttpSignature.SignatureHeader));
        var exposedHeaders = string.Join(
            '\n',
            request.Headers.Concat(request.Content!.Headers).Select(header => $"{header.Key}:{string.Join(',', header.Value)}"));
        Assert.DoesNotContain(Key, exposedHeaders, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handler_RejectsUnsignedOrTamperedResponse()
    {
        using var inner = new SignedTestHandler(Key, signResponse: false, null);
        using var client = new HttpClient(new InternalHttpSignatureHandler(Key, inner))
        {
            BaseAddress = new Uri("http://127.0.0.1:5092")
        };

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("/internal/media/v1/status"));
    }

    [Fact]
    public async Task Handler_AcceptsValidSignedResponse()
    {
        string? capturedSignature = null;
        using var inner = new SignedTestHandler(Key, signResponse: true, request =>
        {
            request.Headers.TryGetValues(InternalHttpSignature.SignatureHeader, out var values);
            capturedSignature = values?.SingleOrDefault();
        });
        using var client = new HttpClient(new InternalHttpSignatureHandler(Key, inner))
        {
            BaseAddress = new Uri("http://127.0.0.1:5092")
        };

        using var response = await client.GetAsync("/internal/media/v1/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(capturedSignature));
        Assert.NotEqual(Key, capturedSignature);
    }

    private sealed class SignedTestHandler(
        string key,
        bool signResponse,
        Action<HttpRequestMessage>? inspectRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            inspectRequest?.Invoke(request);
            var nonce = request.Headers.GetValues(InternalHttpSignature.NonceHeader).Single();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            if (signResponse)
            {
                response.Headers.TryAddWithoutValidation(
                    InternalHttpSignature.ResponseSignatureHeader,
                    InternalHttpSignature.ComputeResponseSignature(
                        Encoding.UTF8.GetBytes(key),
                        nonce,
                        200));
            }

            return Task.FromResult(response);
        }
    }
}
