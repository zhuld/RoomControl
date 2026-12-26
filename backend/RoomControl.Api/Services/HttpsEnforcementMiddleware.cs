using System.Net;

namespace RoomControl.Api.Services;

/// <summary>在 HTTP 请求管道中处理Https Enforcement Middleware相关逻辑。</summary>
/// <summary>执行Https Enforcement Middleware的具体处理。</summary>
public sealed class HttpsEnforcementMiddleware(
    RequestDelegate next,
    IConfiguration configuration,
    IHostEnvironment environment)
{
    /// <summary>保存所属实例的allow Insecure Http状态。</summary>
    private readonly bool _allowInsecureHttp =
        configuration.GetValue("Authentication:AllowInsecureHttp", false);

    /// <summary>执行Invoke的具体处理。</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // remoteIpAddress：保存地址值。
        var remoteIpAddress = context.Connection.RemoteIpAddress;
        if (!environment.IsDevelopment() &&
            !_allowInsecureHttp &&
            !context.Request.IsHttps &&
            (remoteIpAddress is null || !IPAddress.IsLoopback(remoteIpAddress)))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "HTTPS required",
                detail: "生产环境必须通过 HTTPS 访问。")
                .ExecuteAsync(context);
            return;
        }

        await next(context);
    }
}
