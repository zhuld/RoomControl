using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证登录日志：操作者为成功登录的账号，对象为来源 IP。</summary>
public sealed class AuditLogAuthTargetTests
{
    /// <summary>执行解析或确定Actor_Uses Successful Login Username处理。</summary>
    [Fact]
    public void ResolveActor_UsesSuccessfulLoginUsername()
    {
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Items[AuditLogAuthTarget.UsernameItemKey] = "bob";

        Assert.Equal("bob", AuditLogAuthTarget.ResolveActor(context));
    }

    /// <summary>执行解析或确定Actor_Falls Back To Principal Name处理。</summary>
    [Fact]
    public void ResolveActor_FallsBackToPrincipalName()
    {
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "admin")],
            "test"));

        Assert.Equal("admin", AuditLogAuthTarget.ResolveActor(context));
    }

    /// <summary>执行解析或确定Actor_Returns Anonymous For Failed Login处理。</summary>
    [Fact]
    public void ResolveActor_ReturnsAnonymousForFailedLogin()
    {
        Assert.Equal("anonymous", AuditLogAuthTarget.ResolveActor(new DefaultHttpContext()));
    }

    [Theory]
    [InlineData("10.1.2.3", "IP 10.1.2.3")]
    /// <summary>执行构造_Records Client Ip处理。</summary>
    [InlineData("::ffff:192.168.1.20", "IP 192.168.1.20")]
    /// <summary>执行构造_Records Client Ip处理。</summary>
    [InlineData("::1", "IP 127.0.0.1")]
    public void Build_RecordsClientIp(string address, string expected)
    {
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);

        Assert.Equal(expected, AuditLogAuthTarget.Build(context));
    }

    /// <summary>执行构造_Uses Real Ip Header From Loopback Proxy处理。</summary>
    [Fact]
    public void Build_UsesRealIpHeaderFromLoopbackProxy()
    {
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        context.Request.Headers["X-Real-IP"] = "203.0.113.9";

        Assert.Equal("IP 203.0.113.9", AuditLogAuthTarget.Build(context));
    }

    /// <summary>执行构造_Uses Cloudflare Header From Loopback Proxy处理。</summary>
    [Fact]
    public void Build_UsesCloudflareHeaderFromLoopbackProxy()
    {
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["CF-Connecting-IP"] = "198.51.100.7";

        Assert.Equal("IP 198.51.100.7", AuditLogAuthTarget.Build(context));
    }

    /// <summary>执行构造_Ignores Proxy Headers From Remote Clients处理。</summary>
    [Fact]
    public void Build_IgnoresProxyHeadersFromRemoteClients()
    {
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.50");
        context.Request.Headers["X-Real-IP"] = "198.51.100.7";

        Assert.Equal("IP 203.0.113.50", AuditLogAuthTarget.Build(context));
    }
}
