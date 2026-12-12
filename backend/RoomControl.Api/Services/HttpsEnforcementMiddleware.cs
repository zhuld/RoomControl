using System.Net;

namespace RoomControl.Api.Services;

public sealed class HttpsEnforcementMiddleware(
    RequestDelegate next,
    IConfiguration configuration,
    IHostEnvironment environment)
{
    private readonly bool _allowInsecureHttp =
        configuration.GetValue("Authentication:AllowInsecureHttp", false);

    public async Task InvokeAsync(HttpContext context)
    {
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
