using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class HttpsEnforcementMiddlewareTests
{
    [Fact]
    public async Task Production_RejectsHttpUnlessExplicitlyAllowed()
    {
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => { });
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.RequestServices = services;

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Production_AllowsLoopbackHttp()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => nextCalled = true);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Loopback;

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task Production_AllowsHttpsWithoutInsecureOptIn()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => nextCalled = true);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task Production_AllowsHttpWhenExplicitlyOptedIn()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware("Production", allowInsecureHttp: true, () => nextCalled = true);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task Development_AllowsHttpWithoutInsecureOptIn()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware("Development", allowInsecureHttp: false, () => nextCalled = true);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    private static HttpsEnforcementMiddleware CreateMiddleware(
        string environmentName,
        bool allowInsecureHttp,
        Action nextCalled)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:AllowInsecureHttp"] = allowInsecureHttp.ToString()
            })
            .Build();
        var environment = new TestEnvironment(environmentName);

        return new HttpsEnforcementMiddleware(
            _ =>
            {
                nextCalled();
                return Task.CompletedTask;
            },
            configuration,
            environment);
    }

    private sealed class TestEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "RoomControl.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
