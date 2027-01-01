using Microsoft.AspNetCore.Http;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证审计范围判断：回收站设置读取不审计，回收站录像下载只按 GUID 路径审计。</summary>
public sealed class AuditRequestClassifierTests
{
    [Theory]
    [InlineData("GET", "/api/camera/recordings/trash/settings", false)]
    [InlineData("GET", "/api/camera/recordings/trash/8f14e45f-ceea-467a-9c0b-1c0f2f2d3a4b", true)]
    [InlineData("PUT", "/api/camera/recordings/trash/settings", true)]
    [InlineData("PUT", "/api/auth/ui-preferences", false)]
    public void ClassifiesAuditedRequests(string method, string path, bool expected)
    {
        // context：构造只包含请求方法与路径的上下文，用于命中审计范围判断。
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;

        Assert.Equal(expected, AuditRequestClassifier.IsAuditedRequest(context));
    }
}
