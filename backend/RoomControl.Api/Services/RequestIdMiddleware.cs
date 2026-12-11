using Serilog.Context;

namespace RoomControl.Api.Services;

/// <summary>为每个请求确定关联 ID，回写响应头并注入日志上下文。</summary>
public sealed class RequestIdMiddleware(RequestDelegate next)
{
    private const string HeaderName = "X-Request-Id";
    private const int MaxLength = 128;

    public async Task InvokeAsync(HttpContext context)
    {
        var requestId = context.Request.Headers[HeaderName].ToString().Trim();
        if (requestId.Length == 0 || requestId.Length > MaxLength || requestId.Any(char.IsControl))
        {
            // 未提供或格式不可信时使用框架生成的 trace 标识。
            requestId = context.TraceIdentifier;
        }

        context.TraceIdentifier = requestId;
        context.Response.Headers[HeaderName] = requestId;
        using (LogContext.PushProperty("RequestId", requestId))
        {
            await next(context);
        }
    }
}
