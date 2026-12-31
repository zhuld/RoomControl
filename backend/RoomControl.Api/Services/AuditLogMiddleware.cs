using Microsoft.AspNetCore.Routing;
using RoomControl.Api.Models;
using System.Text.Json;

namespace RoomControl.Api.Services;

/// <summary>记录 API 写操作与登录尝试，不保存请求正文或凭据。</summary>
public sealed partial class AuditLogMiddleware(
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
        if (!IsAuditedRequest(context))
        {
            await next(context);
            return;
        }

        var category = GetCategory(path);
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? path;
        // 云台请求的动作细节在请求体中，需要提前缓冲读取后再交给后续处理。
        var ptzAction = await ResolvePtzActionAsync(context, route);
        // 配置导出需区分是否包含明文摄像头密码，避免审计只记录笼统的“导出配置”。
        var exportSecretsAction = IsConfigExportRequest(path, route) && HttpMethods.IsGet(method)
            ? IsTruthyQueryValue(context.Request.Query["includeSecrets"])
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

    /// <summary>从云台请求体与路由值提取方向、动作和预置位编号，生成更精确的审计动作。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="route">匹配到的路由模板。</param>
    /// <returns>非云台请求返回 null。</returns>
    /// <remarks>读取请求体前启用缓冲并在读取后复位流位置，保证后续模型绑定仍能读取原始 JSON。</remarks>
    private static async Task<string?> ResolvePtzActionAsync(HttpContext context, string route)
    {
        var path = context.Request.Path.Value;
        if (string.IsNullOrEmpty(path) ||
            !path.Contains("/camera/ptz", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? direction = null;
        bool? moving = null;
        if (HttpMethods.IsPost(context.Request.Method) &&
            context.Request.ContentLength is not 0)
        {
            try
            {
                context.Request.EnableBuffering();
                context.Request.Body.Position = 0;
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                var root = document.RootElement;
                // direction 可能是数字枚举或字符串，统一保留原始文本交由动作解析层翻译。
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
                // 请求体非法 JSON 时仍复位流，让后续处理给出原本的 400 响应。
                context.Request.Body.Position = 0;
            }
        }

        int? presetId = null;
        if (context.Request.RouteValues.TryGetValue("presetId", out var rawPresetId) &&
            int.TryParse(rawPresetId?.ToString(), out var parsedPresetId))
        {
            presetId = parsedPresetId;
        }
        return AuditLogActions.ResolvePtz(route, direction, moving, presetId);
    }

    /// <summary>判断请求是否需要审计：/api/ 下的写操作，以及敏感读取（配置导出、录像下载、备份列表）；跳过界面偏好设置。</summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <returns>需要审计时返回 <c>true</c>。</returns>
    private static bool IsAuditedRequest(HttpContext context)
    {
        var method = context.Request.Method;
        var path = NormalizePath(context.Request.Path.Value);
        if (path.Equals("/api/auth/ui-preferences", StringComparison.OrdinalIgnoreCase) ||
            !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (HttpMethods.IsPost(method) ||
            HttpMethods.IsPut(method) ||
            HttpMethods.IsPatch(method) ||
            HttpMethods.IsDelete(method))
        {
            return true;
        }

        if (!HttpMethods.IsGet(method))
        {
            return false;
        }

        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? string.Empty;
        // 日志查询自身不写审计，避免每次翻页产生新记录破坏分页稳定性并自我放大日志量。
        return IsConfigExportRequest(path, route) ||
            path.Equals("/api/backups", StringComparison.OrdinalIgnoreCase) ||
            RecordingDownloadPattern().IsMatch(path) ||
            TrashDownloadPattern().IsMatch(path);
    }

    /// <summary>去掉末尾斜杠并保留根路径，避免尾斜杠写法绕过精确路径判断。</summary>
    private static string NormalizePath(string? path)
    {
        var value = path ?? string.Empty;
        return value.Length > 1 ? value.TrimEnd('/') : value;
    }

    /// <summary>判断请求是否为配置导出端点，同时兼容路由模板与规范化后的请求路径。</summary>
    private static bool IsConfigExportRequest(string path, string route)
    {
        var normalizedRoute = route.TrimEnd('/');
        return path.Equals("/api/config/export", StringComparison.OrdinalIgnoreCase) ||
            normalizedRoute.Equals("/api/config/export", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析查询参数是否表示 true（不区分大小写，兼容模型绑定接受的布尔写法）。</summary>
    private static bool IsTruthyQueryValue(Microsoft.Extensions.Primitives.StringValues values)
    {
        foreach (var value in values)
        {
            if (bool.TryParse(value, out var parsed))
            {
                return parsed;
            }
        }
        return false;
    }

    /// <summary>匹配录像片段下载/预览端点：/api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^/api/rooms/[^/]+/camera/recordings/[^/]+/[^/]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex RecordingDownloadPattern();

    /// <summary>匹配回收站录像下载端点：/api/camera/recordings/trash/{trashId}。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^/api/camera/recordings/trash/[^/]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex TrashDownloadPattern();

    /// <summary>按路由前缀把写操作归入认证、摄像头、任务、控制或配置分类。</summary>
    /// <param name="path">请求路径。</param>
    /// <returns>日志分类常量。</returns>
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
