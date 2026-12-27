using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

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
    public void SharedKeyMustBePresentAndMatch()
    {
        var key = new string('a', 32);
        Assert.Throws<InvalidOperationException>(() => MediaTransportSecurity.ValidateKey("short", "key"));
        Assert.Equal(key, MediaTransportSecurity.ValidateKey(key, "key"));
        Assert.True(MediaTransportSecurity.IsAuthorized(key, key));
        Assert.False(MediaTransportSecurity.IsAuthorized(new string('b', 32), key));
    }
}
