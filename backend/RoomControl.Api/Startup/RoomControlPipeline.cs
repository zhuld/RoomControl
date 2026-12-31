using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Endpoints;
using RoomControl.Api.Hubs;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using Serilog;
using Serilog.Events;

namespace RoomControl.Api.Startup;

/// <summary>按固定顺序装配请求管道；顺序影响安全头、异常处理与审计行为。</summary>
public static class RoomControlPipeline
{
    /// <summary>按固定顺序装配转发头、安全头、限流、异常处理、认证授权与审计中间件。</summary>
    /// <param name="app">Web 应用实例。</param>
    /// <param name="runtime">启动阶段生成的运行时信息，用于日志目录告警。</param>
    public static void UseRoomControlPipeline(this WebApplication app, RoomControlRuntime runtime)
    {
        if (!runtime.LogDirectoryReady)
        {
            app.Logger.LogWarning(
                "日志目录 {LogDirectory} 不可写，本次仅输出到控制台。",
                runtime.LogDirectory);
        }

        // 先解析可信代理头，后续限流和 Cookie 安全策略才能读取原始客户端信息。
        app.UseForwardedHeaders();
        app.Use(async (context, next) =>
        {
            // 部分代理将 WebSocket 的原始协议转发为 ws/wss；HTTP 管道需要对应的 http/https。
            if (string.Equals(context.Request.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
            {
                context.Request.Scheme = "http";
            }
            else if (string.Equals(context.Request.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                context.Request.Scheme = "https";
            }
            await next();
        });
        if (app.Configuration.GetValue("Authentication:AllowInsecureHttp", false))
        {
            app.Logger.LogWarning(
                "已显式启用不安全 HTTP 部署；登录密码与会话 Cookie 可能被网络路径上的攻击者窃听。");
        }
        app.UseMiddleware<HttpsEnforcementMiddleware>();
        // 关联 ID 必须在请求日志之前注入，异常与审计日志会复用同一个标识。
        app.UseMiddleware<RequestIdMiddleware>();
        app.UseSerilogRequestLogging(options =>
        {
            options.MessageTemplate =
                "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
            // 托盘每 5 秒轮询 /health，降到 Debug 避免日志被探针刷满；异常仍按 Error 记录。
            options.GetLevel = (httpContext, _, exception) =>
                exception is not null
                    ? LogEventLevel.Error
                    : httpContext.Request.Path.StartsWithSegments("/health")
                        ? LogEventLevel.Debug
                        : LogEventLevel.Information;
            options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
            {
                diagnosticContext.Set("RequestId", httpContext.TraceIdentifier);
                diagnosticContext.Set("User", httpContext.User.Identity?.Name ?? "anonymous");
            };
        });

        // 配置文件包含 Logo 与全部教室，可能超过全局 1 MB 的请求体上限；
        // 必须在端点绑定请求体之前放宽限制，因此放在中间件而不是端点过滤器里。
        app.UseWhen(
            context => context.Request.Path.Equals("/api/config/import", StringComparison.OrdinalIgnoreCase),
            branch => branch.Use(async (context, next) =>
            {
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
                {
                    feature.MaxRequestBodySize = 16 * 1024 * 1024;
                }
                await next();
            }));

        AddSecurityHeaders(app);
        AddOriginValidation(app);

        app.UseRateLimiter();
        AddExceptionHandler(app);
        if (MediaHostConfiguration.IsRemote(app.Configuration))
        {
            app.UseInternalRequestAuthentication(
                "/internal/media",
                MediaHostConfiguration.ResolveKey(app.Configuration));
        }

        // 部署包将 Vue 构建产物放在 wwwroot；静态页面仍使用同源 API 和 SignalR 地址。
        app.UseDefaultFiles();
        app.UseStaticFiles();

        // 认证授权必须先于审计中间件，审计日志才能拿到当前操作者身份。
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AuditLogMiddleware>();
    }

    /// <summary>注册 REST、SignalR 与 SPA 入口；必须在数据库初始化完成后调用。</summary>
    public static void MapRoomControlEndpoints(this WebApplication app, string apiVersion)
    {
        // 端点按领域拆分到 Endpoints 目录；这里只负责匿名入口与受保护分组的注册。
        app.MapPublicEndpoints(apiVersion);
        app.MapPublicAuthEndpoints();
        app.MapMediaCatalogEndpoints();

        // 除显式 AllowAnonymous 的端点外，API 默认要求有效会话；全部 API 端点统一限流。
        var api = app.MapGroup("/api").RequireAuthorization().RequireRateLimiting("api");
        api.MapAuthEndpoints();
        api.MapLogEndpoints();
        api.MapUserEndpoints();
        api.MapSiteEndpoints();
        api.MapLocationEndpoints();
        api.MapControllerEndpoints();
        api.MapRoomEndpoints();
        api.MapScheduleEndpoints();
        api.MapManualTaskEndpoints();
        api.MapConfigEndpoints();
        api.MapDiagnosticsEndpoints();
        api.MapBackupEndpoints();
        api.MapGet("/mediamtx/version", async (
            HttpContext context,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { version = await mediaMtx.GetVersionAsync(cancellationToken) });
        });

        // 机器可读的接口契约；与管理接口一致，仅管理员可读取。
        app.MapOpenApi("/api/openapi/{documentName}.json").RequireAuthorization("AdminOnly");

        // SignalR 与 REST 共用 Cookie 会话；未知 API 路径返回 404，其余未匹配请求交给单页应用入口。
        app.MapHub<ControlHub>("/hubs/control").RequireAuthorization();
        app.Map("/api/{**path}", () => Results.NotFound());
        app.MapFallbackToFile("index.html");
    }

    /// <summary>为响应附加安全头、CSP 与缓存控制，并仅在 HTTPS 请求下声明 HSTS。</summary>
    /// <param name="app">Web 应用实例。</param>
    private static void AddSecurityHeaders(WebApplication app)
    {
        // 统一附加安全响应头；仅允许嵌入配置好的 MediaMTX WebRTC 播放页。
        // 通过 OnStarting 写入，确保异常处理清空响应后仍会带上这些头。
        var allowAnyWebSocket = app.Configuration.GetValue("Security:AllowAnyWebSocket", false);
        // 额外允许的 connect-src 来源，用于非同源部署的代理或媒体地址。
        var allowedConnectSources =
            app.Configuration.GetSection("Security:AllowedConnectSources").Get<string[]>() ?? [];
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                // 仅摄像头 WebRTC 重定向端点允许同源 iframe 嵌入，其余页面禁止被嵌入。
                var isCameraPlaybackRedirect =
                    context.Request.Path.StartsWithSegments("/api/rooms") &&
                    context.Request.Path.Value?.EndsWith("/camera/webrtc", StringComparison.OrdinalIgnoreCase) == true;
                var mediaMtxOrigin = GetMediaMtxOrigin(
                    app.Configuration["Camera:MediaMtxWebRtcUrl"],
                    context);
                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = isCameraPlaybackRedirect ? "SAMEORIGIN" : "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                // 跨源隔离：页面、脚本与接口都不应被外部文档嵌入或跨源读取。
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                headers["Cross-Origin-Resource-Policy"] = "same-origin";
                headers["X-Permitted-Cross-Domain-Policies"] = "none";
                // 前端由同源静态资源构成，SignalR 走同源 WebSocket；默认只允许同源连接，
                // 避免 CSP 形同虚设地放行任意 ws/wss 主机。特殊代理场景可用配置显式放宽。
                headers["Content-Security-Policy"] =
                    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                    "img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' blob:; " +
                    $"frame-src 'self' {mediaMtxOrigin}; " +
                    $"connect-src {BuildConnectSources(context, allowAnyWebSocket, allowedConnectSources)}; " +
                    $"object-src 'none'; base-uri 'self'; " +
                    $"frame-ancestors {(isCameraPlaybackRedirect ? "'self'" : "'none'")}; form-action 'self'";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
                // 仅在 TLS 终止后的请求上声明 HSTS，纯 HTTP 局域网部署保持兼容。
                if (context.Request.IsHttps)
                {
                    headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
                }

                // API 返回账号、状态与日志数据，禁止中间缓存保存。
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    headers["Cache-Control"] = "no-store";
                }
                return Task.CompletedTask;
            });
            await next();
        });
    }

    /// <summary>获取 MediaMTX 播放页的 Origin；未配置时按当前主机与默认 WebRTC 端口推断。</summary>
    /// <param name="configuredUrl">配置的 MediaMTX WebRTC 地址，可为空。</param>
    /// <param name="context">当前请求上下文，用于推断协议与主机。</param>
    /// <returns>合法的 http/https Origin；配置无效时返回 <c>'none'</c>。</returns>
    private static string GetMediaMtxOrigin(string? configuredUrl, HttpContext context)
    {
        // 未配置地址时假定 MediaMTX 与本服务同主机并监听默认 8889 端口。
        var fallbackScheme = context.Request.IsHttps ? "https" : "http";
        var url = string.IsNullOrWhiteSpace(configuredUrl)
            ? $"{fallbackScheme}://{context.Request.Host.Host}:8889"
            : configuredUrl.Trim();
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https"
                ? uri.GetLeftPart(UriPartial.Authority)
                : "'none'";
    }

    /// <summary>拒绝来自非同源页面的 API 与 SignalR 请求，作为 SameSite Cookie 之外的 CSRF 纵深防护。</summary>
    /// <param name="app">Web 应用实例。</param>
    private static void AddOriginValidation(WebApplication app)
    {
        // 浏览器会为跨站 API/Hub 请求带上 Origin。与站点不一致时直接拒绝，
        // 作为 SameSite=Strict Cookie 之外的 CSRF 纵深；非浏览器客户端未带 Origin 时保持兼容。
        var allowedOrigins =
            app.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>() ?? [];
        app.Use(async (context, next) =>
        {
            // 仅浏览器跨站请求携带 Origin；非浏览器客户端不带该头时保持兼容。
            var origin = context.Request.Headers["Origin"].ToString().TrimEnd('/');
            // 只校验 API 与 Hub 路径，静态资源与单页回退不参与来源限制。
            var isApiOrHub = context.Request.Path.StartsWithSegments("/api") ||
                context.Request.Path.StartsWithSegments("/hubs");
            if (origin.Length > 0 && isApiOrHub)
            {
                // 允许当前请求的协议与主机，以及配置白名单中的额外来源。
                var expected = $"{context.Request.Scheme}://{context.Request.Host}".TrimEnd('/');
                var isAllowed = string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase) ||
                    allowedOrigins.Any(item =>
                        string.Equals(item.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase));
                if (!isAllowed)
                {
                    await Results.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Request origin not allowed",
                        detail: "请求来源与站点不一致，已拒绝该操作。").ExecuteAsync(context);
                    return;
                }
            }

            await next();
        });
    }

    /// <summary>将业务异常映射为 ProblemDetails 状态码，并只向客户端暴露可预期错误的中文原因。</summary>
    /// <param name="app">Web 应用实例。</param>
    private static void AddExceptionHandler(WebApplication app)
    {
        app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
        {
            // 从异常处理特性读取原始异常并映射为稳定状态码。
            var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            var (statusCode, title) = exception switch
            {
                KeyNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
                // 请求体读取失败（格式错误或超过大小上限）由框架以 BadHttpRequestException 抛出。
                BadHttpRequestException badRequest => (badRequest.StatusCode, "Invalid request"),
                ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request"),
                ControllerUnavailableException =>
                    (StatusCodes.Status503ServiceUnavailable, "Controller unavailable"),
                CameraUnavailableException =>
                    (StatusCodes.Status503ServiceUnavailable, "Camera unavailable"),
                MediaUnavailableException =>
                    (StatusCodes.Status503ServiceUnavailable, "Media unavailable"),
                ModuleControlException =>
                    (StatusCodes.Status503ServiceUnavailable, "Service unavailable"),
                ConflictException => (StatusCodes.Status409Conflict, "Operation cannot be completed"),
                // 乐观并发令牌不匹配说明其他请求已先更新同一资源。
                DbUpdateConcurrencyException =>
                    (StatusCodes.Status409Conflict, "Operation cannot be completed"),
                // 唯一约束冲突来自并发写入，属于可预期的 409；其余数据库更新失败仍按服务端故障处理。
                DbUpdateException dbUpdate when DatabaseErrorClassifier.IsUniqueConstraintViolation(dbUpdate)
                    => (StatusCodes.Status409Conflict, "Operation cannot be completed"),
                _ => (StatusCodes.Status500InternalServerError, "Unexpected server error")
            };

            if (statusCode >= StatusCodes.Status500InternalServerError && exception is not null)
            {
                app.Logger.LogError(exception, "Unhandled request failure.");
            }

            context.Response.StatusCode = statusCode;
            // 除真正的服务端故障外都返回中文 detail；503（如中控离线）属于可预期状态，保留原因供界面提示。
            var detail = exception switch
            {
                _ when statusCode == StatusCodes.Status500InternalServerError => null,
                BadHttpRequestException => statusCode == StatusCodes.Status413PayloadTooLarge
                    ? "请求内容过大。"
                    : "请求内容格式不正确。",
                DbUpdateConcurrencyException => "数据已被其他用户修改，请刷新后重试。",
                DbUpdateException => "数据与现有记录冲突，请刷新后重试。",
                _ => exception?.Message
            };
            await Results.Problem(
                statusCode: statusCode,
                title: title,
                detail: detail,
                extensions: new Dictionary<string, object?> { ["traceId"] = context.TraceIdentifier })
                .ExecuteAsync(context);
        }));
    }

    /// <summary>生成 CSP 的 connect-src 来源列表：同源、当前主机 WebSocket 与配置的额外来源。</summary>
    /// <param name="context">当前请求上下文，用于推断主机与 WebSocket 协议。</param>
    /// <param name="allowAnyWebSocket">为 true 时放行任意 ws/wss 主机。</param>
    /// <param name="allowedConnectSources">配置显式放行的额外连接来源。</param>
    /// <returns>空格分隔并去重后的 CSP 来源表达式。</returns>
    private static string BuildConnectSources(
        HttpContext context,
        bool allowAnyWebSocket,
        IReadOnlyList<string> allowedConnectSources)
    {
        if (allowAnyWebSocket)
        {
            return "'self' ws: wss:";
        }

        var sources = new List<string> { "'self'" };
        // host：目标主机名或 IP 地址。
        var host = context.Request.Host.Value;
        if (!string.IsNullOrWhiteSpace(host))
        {
            // 同源 WebSocket 的协议需与页面协议对应（HTTPS 用 wss，HTTP 用 ws）。
            var scheme = context.Request.IsHttps ? "wss" : "ws";
            sources.Add($"{scheme}://{host}");
        }
        sources.AddRange(
            allowedConnectSources
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim()));
        return string.Join(' ', sources.Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
