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
    // 强制 HTTPS 时不再对回环请求豁免，防止本机反向代理未转发真实客户端地址时绕过。
    private readonly bool _requireHttps =
        configuration.GetValue("Authentication:RequireHttps", false);

    /// <summary>检查请求是否满足 HTTPS 要求，不满足时返回 ProblemDetails 并终止管道。</summary>
    /// <remarks>开启 Authentication:RequireHttps 后不再豁免回环请求，避免本机代理未转发真实来源时绕过。</remarks>
    public async Task InvokeAsync(HttpContext context)
    {
        // 开发环境不强制；生产环境默认只豁免直接回环访问，RequireHttps 开启后回环也必须使用 HTTPS。
        var remoteIpAddress = context.Connection.RemoteIpAddress;
        if (!environment.IsDevelopment() &&
            !_allowInsecureHttp &&
            !context.Request.IsHttps &&
            (_requireHttps || remoteIpAddress is null || !IPAddress.IsLoopback(remoteIpAddress)))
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
