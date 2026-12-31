using Serilog.Context;

namespace RoomControl.Api.Services;

/// <summary>为每个请求确定关联 ID，回写响应头并注入日志上下文。</summary>
/// <remarks>优先采用调用方传入的 X-Request-Id；缺失、超长或含控制字符时回退为框架 trace 标识。</remarks>
public sealed class RequestIdMiddleware(RequestDelegate next)
{
    /// <summary>请求与响应中携带关联 ID 的 HTTP 头名称。</summary>
    private const string HeaderName = "X-Request-Id";
    /// <summary>接受外部传入关联 ID 的最大长度；超过时回退为框架 trace 标识。</summary>
    private const int MaxLength = 128;

    /// <summary>解析或生成关联 ID，写入 TraceIdentifier 与响应头，并在日志上下文中执行后续管道。</summary>
    /// <param name="context">当前 HTTP 请求上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        // 仅接受长度 1–128 且不含控制字符的客户端值，防止日志注入与响应头异常。
        var requestId = context.Request.Headers[HeaderName].ToString().Trim();
        if (requestId.Length == 0 || requestId.Length > MaxLength || requestId.Any(char.IsControl))
        {
            // 未提供或格式不可信时使用框架生成的 trace 标识。
            requestId = context.TraceIdentifier;
        }

        // 统一请求追踪标识并回写响应头，同时把关联 ID 注入 Serilog 日志上下文。
        context.TraceIdentifier = requestId;
        context.Response.Headers[HeaderName] = requestId;
        using (LogContext.PushProperty("RequestId", requestId))
        {
            await next(context);
        }
    }
}
