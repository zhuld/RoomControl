using RoomControl.Api.Services;

namespace RoomControl.Tests;

public sealed class MediaTransportSecurityTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5092")]
    [InlineData("http://localhost:5092")]
    [InlineData("https://media.example:5092")]
    public void ValidateEndpointAcceptsLoopbackHttpOrHttps(string endpoint)
    {
        Assert.Equal(endpoint, MediaTransportSecurity.ValidateEndpoint(endpoint, "endpoint").GetLeftPart(UriPartial.Authority));
    }

    [Theory]
    [InlineData("http://192.0.2.1:5092")]
    [InlineData("http://media.example:5092")]
    [InlineData("https://user:password@media.example")]
    public void ValidateEndpointRejectsUnsafeAddresses(string endpoint)
    {
        Assert.Throws<InvalidOperationException>(() => MediaTransportSecurity.ValidateEndpoint(endpoint, "endpoint"));
    }

    [Fact]
    public void SharedKeyMustBePresentAndLongEnough()
    {
        var key = new string('a', 32);
        Assert.Throws<InvalidOperationException>(() => MediaTransportSecurity.ValidateKey("short", "key"));
        Assert.Equal(key, MediaTransportSecurity.ValidateKey(key, "key"));
    }

    [Theory]
    [InlineData("replace-with-a-random-secret-at-least-32-bytes")]
    [InlineData("CHANGE-ME-to-a-random-secret-value-000000")]
    [InlineData("placeholder-secret-value-that-is-long-enough")]
    public void SharedKeyRejectsDocumentedPlaceholders(string key)
    {
        Assert.Throws<InvalidOperationException>(() => MediaTransportSecurity.ValidateKey(key, "key"));
    }
}
