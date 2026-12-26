using Microsoft.AspNetCore.Routing;
using RoomControl.Api.Models;
using System.Text.Json;

namespace RoomControl.Api.Services;

/// <summary>记录 API 写操作与登录尝试，不保存请求正文或凭据。</summary>
public sealed class AuditLogMiddleware(
    /// <summary>下一中间件委托。</summary>
    RequestDelegate next,
    /// <summary>审计日志写入器。</summary>
    AuditLogWriter auditLogWriter,
    /// <summary>日志记录器。</summary>
    ILogger<AuditLogMiddleware> logger)
{
    /// <summary>处理 HTTP 请求并记录审计日志。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="targetResolver">审计目标解析器。</param>
    public async Task InvokeAsync(HttpContext context, AuditLogTargetResolver targetResolver)
    {
        // method：保存method值。
        var method = context.Request.Method;
        // path：文件或资源的完整路径。
        var path = context.Request.Path.Value ?? string.Empty;
        if (!IsAuditedRequest(method, path))
        {
            await next(context);
            return;
        }

        // category：保存category值。
        var category = GetCategory(path);
        // route：保存route值。
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? path;
        // ptzAction：保存ptz Action值。
        var ptzAction = await ResolvePtzActionAsync(context, route);
        // 在操作执行前解析对象，删除请求也能记录被删除的控制点/教室名称。
        var routeTarget = await ResolveTargetAsync(context, targetResolver);

        context.Response.OnStarting(async () =>
        {
            try
            {
                // 创建类请求优先记录新建对象（响应 Location），否则记录路由中的对象。
                var createdTarget = await ResolveLocationAsync(context, targetResolver);
                // target：保存target值。
                var target = createdTarget ?? routeTarget;
                // 认证类请求：操作者记录成功登录的账号，对象记录来源 IP。
                var isAuth = category == AuditLogCategories.Authentication;
                // targetLabel：保存target Label值。
                var targetLabel = isAuth
                    ? AuditLogAuthTarget.Build(context)
                    : target?.Label ?? string.Empty;
                // actor：保存actor值。
                var actor = isAuth
                    ? AuditLogAuthTarget.ResolveActor(context)
                    : context.User.Identity?.Name ?? "anonymous";
                await auditLogWriter.WriteAsync(
                    category,
                    ptzAction ?? AuditLogActions.Resolve(method, route, target?.Detail),
                    targetLabel,
                    actor,
                    context.Response.StatusCode);
            }
            // exception：当前捕获并用于诊断的异常对象。
            catch (Exception exception)
            {
                // 日志失败不能影响原请求的响应。
                logger.LogWarning(exception, "Failed to write audit log entry for {Method} {Path}.", method, path);
            }
        });

        await next(context);
        if (!context.Response.HasStarted)
        {
            await context.Response.StartAsync(context.RequestAborted);
        }
    }

    /// <summary>执行解析或确定Target处理。</summary>
    private async Task<AuditTarget?> ResolveTargetAsync(HttpContext context, AuditLogTargetResolver targetResolver)
    {
        // 日志是旁路能力：解析失败时只记录动作，不影响原请求。
        try
        {
            return await targetResolver.ResolveAsync(context);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to resolve audit log target.");
            return null;
        }
    }

    /// <summary>执行解析或确定Location处理。</summary>
    private async Task<AuditTarget?> ResolveLocationAsync(HttpContext context, AuditLogTargetResolver targetResolver)
    {
        try
        {
            return await targetResolver.ResolveLocationAsync(context.Response.Headers.Location.ToString());
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to resolve audit log target from response location.");
            return null;
        }
    }

    /// <summary>执行解析或确定Ptz Action处理。</summary>
    private static async Task<string?> ResolvePtzActionAsync(HttpContext context, string route)
    {
        // path：文件或资源的完整路径。
        var path = context.Request.Path.Value;
        if (string.IsNullOrEmpty(path) ||
            !path.Contains("/camera/ptz", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // direction：保存direction值。
        string? direction = null;
        // moving：保存moving值。
        bool? moving = null;
        if (HttpMethods.IsPost(context.Request.Method) &&
            context.Request.ContentLength is not 0)
        {
            try
            {
                context.Request.EnableBuffering();
                context.Request.Body.Position = 0;
                // document：异步操作返回的 已解析的结构化文档。
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                // root：目录或查找范围的根路径。
                var root = document.RootElement;
                if (root.TryGetProperty("direction", out var directionElement))
                {
                    direction = directionElement.ValueKind == JsonValueKind.String
                        ? directionElement.GetString()
                        : directionElement.GetRawText();
                }
                if (root.TryGetProperty("moving", out var movingElement) &&
                    movingElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    moving = movingElement.GetBoolean();
                }
                context.Request.Body.Position = 0;
            }
            catch (JsonException)
            {
                context.Request.Body.Position = 0;
            }
        }

        // presetId：preset Id唯一标识。
        int? presetId = null;
        if (context.Request.RouteValues.TryGetValue("presetId", out var rawPresetId) &&
            int.TryParse(rawPresetId?.ToString(), out var parsedPresetId))
        {
            presetId = parsedPresetId;
        }
        return AuditLogActions.ResolvePtz(route, direction, moving, presetId);
    }

    /// <summary>判断是否满足Is Audited Request条件。</summary>
    private static bool IsAuditedRequest(string method, string path) =>
        !path.Equals("/api/auth/ui-preferences", StringComparison.OrdinalIgnoreCase) &&
        path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
        (HttpMethods.IsPost(method) ||
         HttpMethods.IsPut(method) ||
         HttpMethods.IsPatch(method) ||
         HttpMethods.IsDelete(method));

    /// <summary>获取Category。</summary>
    internal static string GetCategory(string path)
    {
        if (path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Authentication;
        }
        if (path.Contains("/camera/ptz", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/camera/recordings", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Camera;
        }
        // 定时任务与手动任务的改动都归入「任务」分类，界面按同一栏筛选。
        if (path.StartsWith("/api/schedules", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Schedule;
        }
        // 手动任务的执行属于人工下发，其余定义变更与定时任务一样记入任务分类。
        if (path.StartsWith("/api/manual-tasks", StringComparison.OrdinalIgnoreCase))
        {
            return path.EndsWith("/run", StringComparison.OrdinalIgnoreCase)
                ? AuditLogCategories.Control
                : AuditLogCategories.Schedule;
        }
        if (path.EndsWith("/pulse", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Control;
        }
        return AuditLogCategories.Configuration;
    }
}
