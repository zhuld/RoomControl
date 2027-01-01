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
    /// <remarks>
    /// 只拦截写操作；在响应开始写出前，于 <c>OnStarting</c> 回调中记录最终状态码与操作对象。
    /// 审计属于旁路能力，任何解析或写库失败都只记日志，不影响原请求的正常响应。
    /// </remarks>
    public async Task InvokeAsync(HttpContext context, AuditLogTargetResolver targetResolver)
    {
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? string.Empty;
        if (!AuditRequestClassifier.IsAuditedRequest(context))
        {
            await next(context);
            return;
        }

        var category = AuditRequestClassifier.GetCategory(path);
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? path;
        // 云台请求的动作细节在请求体中，需要提前缓冲读取后再交给后续处理。
        var ptzAction = await AuditPtzActionResolver.ResolveAsync(context, route);
        // 配置导出需区分是否包含明文摄像头密码，避免审计只记录笼统的“导出配置”。
        var exportSecretsAction = AuditRequestClassifier.IsConfigExportRequest(path, route) && HttpMethods.IsGet(method)
            ? AuditRequestClassifier.IsTruthyQueryValue(context.Request.Query["includeSecrets"])
                ? "导出配置（含明文凭据）"
                : "导出配置"
            : null;
        // 在操作执行前解析对象，删除请求也能记录被删除的控制点/教室名称。
        var routeTarget = await ResolveTargetAsync(context, targetResolver);

        // 响应开始写出前回调，此时状态码和 Location 头已确定。
        context.Response.OnStarting(async () =>
        {
            try
            {
                // 创建类请求优先记录新建对象（响应 Location），否则记录路由中的对象。
                var createdTarget = await ResolveLocationAsync(context, targetResolver);
                var target = createdTarget ?? routeTarget;
                // 认证类请求：操作者记录成功登录的账号，对象记录来源 IP。
                var isAuth = category == AuditLogCategories.Authentication;
                var targetLabel = isAuth
                    ? AuditLogAuthTarget.Build(context)
                    : target?.Label ?? string.Empty;
                var actor = isAuth
                    ? AuditLogAuthTarget.ResolveActor(context)
                    : context.User.Identity?.Name ?? "anonymous";
                await auditLogWriter.WriteAsync(
                    category,
                    ptzAction ?? exportSecretsAction ?? AuditLogActions.Resolve(method, route, target?.Detail),
                    targetLabel,
                    actor,
                    context.Response.StatusCode);
            }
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

    /// <summary>在操作执行前解析路由对应的日志对象；失败时降级为只记录动作。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="targetResolver">审计目标解析器。</param>
    /// <returns>操作对象；解析失败时返回 null。</returns>
    private async Task<AuditTarget?> ResolveTargetAsync(HttpContext context, AuditLogTargetResolver targetResolver)
    {
        // 日志是旁路能力：解析失败时只记录动作，不影响原请求。
        try
        {
            return await targetResolver.ResolveAsync(context);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to resolve audit log target.");
            return null;
        }
    }

    /// <summary>创建类请求在响应开始阶段用 Location 头解析新建对象；失败时返回 null。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="targetResolver">审计目标解析器。</param>
    /// <returns>新建对象；无法解析时返回 null。</returns>
    private async Task<AuditTarget?> ResolveLocationAsync(HttpContext context, AuditLogTargetResolver targetResolver)
    {
        try
        {
            return await targetResolver.ResolveLocationAsync(context.Response.Headers.Location.ToString());
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to resolve audit log target from response location.");
            return null;
        }
    }

    /// <summary>按路由前缀把写操作归入认证、摄像头、任务、控制或配置分类。</summary>
    internal static string GetCategory(string path) => AuditRequestClassifier.GetCategory(path);
}
