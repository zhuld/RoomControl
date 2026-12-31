using System.Net;

namespace RoomControl.Api.Services;

/// <summary>生产环境强制 HTTPS：非回环地址的明文 HTTP 请求在进入业务管道前返回 400。</summary>
public sealed class HttpsEnforcementMiddleware(
    RequestDelegate next,
    IConfiguration configuration,
    IHostEnvironment environment)
{
    // 显式允许非回环 HTTP 明文传输的开关（例如内网受控部署）；默认关闭。
    private readonly bool _allowInsecureHttp =
        configuration.GetValue("Authentication:AllowInsecureHttp", false);

    /// <summary>检查请求是否满足 HTTPS 要求，不满足时返回 ProblemDetails 并终止管道。</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // 开发环境与回环地址请求（本机反向代理/健康检查）不强制 HTTPS。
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
