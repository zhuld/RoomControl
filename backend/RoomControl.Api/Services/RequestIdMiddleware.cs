using Serilog.Context;

namespace RoomControl.Api.Services;

/// <summary>为每个请求确定关联 ID，回写响应头并注入日志上下文。</summary>
public sealed class RequestIdMiddleware(RequestDelegate next)
{
    /// <summary>编译时常量；初始化值为 "X-Request-Id"。</summary>
    private const string HeaderName = "X-Request-Id";
    /// <summary>编译时常量；初始化值为 128。</summary>
    private const int MaxLength = 128;

    /// <summary>执行Invoke的具体处理。</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // requestId：request Id唯一标识。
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
