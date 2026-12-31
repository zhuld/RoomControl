using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证Https Enforcement Middleware Tests相关行为及约束。</summary>
public sealed class HttpsEnforcementMiddlewareTests
{
    /// <summary>执行Production_Rejects Http Unless Explicitly Allowed的具体处理。</summary>
    [Fact]
    public async Task Production_RejectsHttpUnlessExplicitlyAllowed()
    {
        // middleware：保存middleware值。
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => { });
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        // services：保存services值。
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.RequestServices = services;

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    /// <summary>执行Production_Allows Loopback Http的具体处理。</summary>
    [Fact]
    public async Task Production_AllowsLoopbackHttp()
    {
        // nextCalled：保存布尔控制状态。
        var nextCalled = false;
        // middleware：保存middleware值。
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => nextCalled = true);
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Loopback;

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    /// <summary>执行Production_Allows Https Without Insecure Opt In的具体处理。</summary>
    [Fact]
    public async Task Production_AllowsHttpsWithoutInsecureOptIn()
    {
        // nextCalled：保存布尔控制状态。
        var nextCalled = false;
        // middleware：保存middleware值。
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => nextCalled = true);
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    /// <summary>执行Production_Allows Http When Explicitly Opted In的具体处理。</summary>
    [Fact]
    public async Task Production_AllowsHttpWhenExplicitlyOptedIn()
    {
        // nextCalled：保存布尔控制状态。
        var nextCalled = false;
        // middleware：保存middleware值。
        var middleware = CreateMiddleware("Production", allowInsecureHttp: true, () => nextCalled = true);
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    /// <summary>执行Development_Allows Http Without Insecure Opt In的具体处理。</summary>
    [Fact]
    public async Task Development_AllowsHttpWithoutInsecureOptIn()
    {
        // nextCalled：保存布尔控制状态。
        var nextCalled = false;
        // middleware：保存middleware值。
        var middleware = CreateMiddleware("Development", allowInsecureHttp: false, () => nextCalled = true);
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    /// <summary>开启 RequireHttps 后即使回环地址的非 HTTPS 请求也必须被拒绝。</summary>
    [Fact]
    public async Task Production_RequireHttpsRejectsLoopbackHttp()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware("Production", allowInsecureHttp: false, () => nextCalled = true, requireHttps: true);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.RequestServices = services;

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    /// <summary>创建Middleware。</summary>
    private static HttpsEnforcementMiddleware CreateMiddleware(
        string environmentName,
        bool allowInsecureHttp,
        Action nextCalled,
        bool requireHttps = false)
    {
        // configuration：保存configuration值。
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:AllowInsecureHttp"] = allowInsecureHttp.ToString(),
                ["Authentication:RequireHttps"] = requireHttps.ToString()
            })
            .Build();
        // environment：保存environment值。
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

    /// <summary>表示Test Environment相关的数据和职责。</summary>
    /// <summary>验证Test Environment对应的测试场景及约束。</summary>
    private sealed class TestEnvironment(string environmentName) : IHostEnvironment
    {
        /// <summary>获取或设置EnvironmentName的当前值。</summary>
        public string EnvironmentName { get; set; } = environmentName;
        /// <summary>获取或设置ApplicationName的当前值。</summary>
        public string ApplicationName { get; set; } = "RoomControl.Tests";
        /// <summary>获取或设置ContentRootPath的当前值。</summary>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        /// <summary>获取或设置ContentRootFileProvider的当前值。</summary>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
