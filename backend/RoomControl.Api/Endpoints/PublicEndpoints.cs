using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.WebUtilities;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>登录页、健康探针与 MediaMTX 内部鉴权使用的匿名端点。</summary>
internal static class PublicEndpoints
{
    /// <summary>注册匿名公共端点（品牌、版本、健康检查）与仅限内部调用的 MediaMTX 鉴权端点。</summary>
    /// <param name="app">应用路由构建器。</param>
    /// <param name="apiVersion">写入 <c>/api/version</c> 的 API 版本字符串。</param>
    public static IEndpointRouteBuilder MapPublicEndpoints(this IEndpointRouteBuilder app, string apiVersion)
    {
        // GET /api/branding：匿名读取站点品牌与站点时区；尚未保存品牌时返回默认名称/副标题。
        app.MapGet("/api/branding", async (
            ControlDbContext db,
            SiteTimeZone siteTimeZone,
            CancellationToken cancellationToken) =>
        {
            var settings = await db.SiteSettings.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            return Results.Ok(new
            {
                DisplayName = settings?.DisplayName ?? SiteSettings.DefaultDisplayName,
                Subtitle = settings?.Subtitle ?? SiteSettings.DefaultSubtitle,
                LogoDataUrl = settings?.LogoDataUrl,
                // 任务时间按站点时区解释，界面据此提示用户。
                TimeZoneId = siteTimeZone.Id
            });
        }).AllowAnonymous().RequireRateLimiting("public");

        // GET /api/version：匿名返回 API 版本，供前端状态栏核对升级是否生效。
        app.MapGet("/api/version", () => Results.Ok(new { version = apiVersion }))
            .AllowAnonymous()
            .RequireRateLimiting("public");

        // 健康检查用于安装脚本与反向代理探活。live 只表示进程存活，ready 额外验证数据库与磁盘。
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }))
            .RequireRateLimiting("public");
        // GET /health/ready：检查数据库可连接及数据库所在磁盘剩余空间，不满足时返回 503。
        app.MapGet("/health/ready", CheckReadyAsync).RequireRateLimiting("public");
        // GET /health/mediamtx：匿名探测 MediaMTX 控制 API 可用性，禁止缓存，不可用时返回 503 Problem。
        app.MapGet("/health/mediamtx", async (
            HttpContext context,
            MediaMtxClient mediaMtx,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await mediaMtx.IsAvailableAsync(cancellationToken)
                ? (IResult)Results.Ok(new { status = "ok" })
                : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "MediaMTX unavailable");
        }).AllowAnonymous()
            .RequireRateLimiting("public")
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        // POST /internal/mediamtx/auth：MediaMTX 鉴权回调（匿名但限流、不进 OpenAPI）。
        // 放行管理接口动作；仅允许本机回环 RTSP 中转或 WebRTC 读取路径 room-{房间Id}，且教室已配置摄像头；非回环来源必须使用 HTTPS。
        // 优先校验 roomControlToken 播放令牌与用户安全戳，否则回退校验用户名密码（仅 Admin/Operator 可播放），失败统一 401。
        app.MapPost("/internal/mediamtx/auth", async (
            MediaMtxAuthRequest request,
            HttpContext context,
            UserService userService,
            LoginThrottle loginThrottle,
            MediaMtxPlaybackTokenStore playbackTokens,
            MediaMtxRelayTokenStore relayTokens,
            ControlDbContext db,
            IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            var isLocalRequest = context.Connection.RemoteIpAddress is { } remoteAddress &&
                IPAddress.IsLoopback(remoteAddress);
            // 默认只接受同机 MediaMTX 回调；跨主机部署需显式启用 AllowRemoteAuth 且必须使用 HTTPS。
            var allowRemoteAuth = configuration.GetValue("Camera:MediaMtx:AllowRemoteAuth", false);
            // 来源传输安全校验必须先于所有动作放行，包括 api / metrics / pprof 管理动作。
            if (!isLocalRequest && (!allowRemoteAuth || !context.Request.IsHttps))
            {
                return Results.Unauthorized();
            }

            // MediaMTX v1.23 起弃用 authHTTPExclude，管理接口鉴权也统一回调到本端点；
            // 仅在通过来源与传输校验后放行管理动作，其访问控制仍依赖 Control API 仅监听回环地址。
            var action = request.Action?.ToLowerInvariant();
            if (action is "api" or "metrics" or "pprof")
            {
                return Results.Ok();
            }

            var isWebRtcRead = string.Equals(action, "read", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(request.Protocol, "webrtc", StringComparison.OrdinalIgnoreCase);
            // 录像路径经 MediaMTX 本机回环 RTSP 读取预览路径；除回环来源 IP 外还必须携带按教室绑定的中转令牌。
            var isLocalRtspRelayRead = string.Equals(action, "read", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(request.Protocol, "rtsp", StringComparison.OrdinalIgnoreCase) &&
                IPAddress.TryParse(request.Ip, out var sourceIp) &&
                IPAddress.IsLoopback(sourceIp);
            // 同时校验请求动作/协议、路径格式及教室摄像头配置，任一不满足都按未授权处理。
            // 路径支持传统 room-{房间Id} 与多摄像头 room-{房间Id}-camera-{摄像头Id} 两种形式。
            if (!(isWebRtcRead || isLocalRtspRelayRead) ||
                !TryGetRoomAndCameraIds(request.Path, out var roomId, out var cameraId) ||
                !await IsAuthorizedCameraPathAsync(db, roomId, cameraId, cancellationToken))
            {
                return Results.Unauthorized();
            }

            var query = QueryHelpers.ParseQuery(request.Query ?? string.Empty);

            // 录像中转读取必须校验服务端签发的教室绑定令牌，不能仅凭自报回环 IP 放行。
            if (isLocalRtspRelayRead)
            {
                return query.TryGetValue("roomControlRelayToken", out var relayValues) &&
                    relayValues.Count == 1 &&
                    relayTokens.Validate(roomId, relayValues[0])
                        ? Results.Ok()
                        : Results.Unauthorized();
            }
            if (query.TryGetValue("roomControlToken", out var tokenValues))
            {
                // 只要携带了 roomControlToken 就按令牌路径鉴权，令牌非法时不再回退到用户名密码。
                if (tokenValues.Count != 1 ||
                    string.IsNullOrWhiteSpace(tokenValues[0]) ||
                    !playbackTokens.TryGetGrant(tokenValues[0]!, roomId, out var userId, out var securityStamp))
                {
                    return Results.Unauthorized();
                }

                // 令牌绑定的用户必须仍启用、安全戳一致且具备播放角色。
                var userCanPlay = await db.Users.AsNoTracking().AnyAsync(
                    user => user.Id == userId &&
                        user.IsActive &&
                        user.SecurityStamp == securityStamp &&
                        (user.Role == UserRole.Admin || user.Role == UserRole.Operator),
                    cancellationToken);
                return userCanPlay ? Results.Ok() : Results.Unauthorized();
            }

            // 回退路径使用与登录相同的失败节流，防止通过 MediaMTX 回调暴力猜测密码。
            using var attempt = await loginThrottle.TryBeginAttemptAsync(request.User, cancellationToken);
            if (attempt is null)
            {
                return Results.Unauthorized();
            }

            var user = userService.Authenticate(request.User, request.Password);
            if (user is null)
            {
                await attempt.RecordFailureAsync(CancellationToken.None);
                return Results.Unauthorized();
            }

            await attempt.RecordSuccessAsync(CancellationToken.None);
            return user.Value.Role is UserRole.Admin or UserRole.Operator
                ? Results.Ok()
                : Results.Unauthorized();
        })
            .AllowAnonymous()
            .RequireRateLimiting("mediamtx-auth")
            .ExcludeFromDescription();

        // 保留原有 /health 语义，兼容现有安装脚本与反向代理探针。
        app.MapGet("/health", CheckReadyAsync).RequireRateLimiting("public");

        return app;
    }

    /// <summary>解析 MediaMTX 路径名中的教室 Id 与可选摄像头 Id，格式不符时返回 <c>false</c> 而不抛异常。</summary>
    private static bool TryGetRoomAndCameraIds(string? path, out Guid roomId, out Guid? cameraId)
    {
        roomId = Guid.Empty;
        cameraId = null;
        if (path is null || !path.StartsWith("room-", StringComparison.Ordinal))
            return false;
        var rest = path.AsSpan("room-".Length);
        // 传统路径：room-{32位教室Id}。
        if (rest.Length == 32 && Guid.TryParseExact(rest, "N", out roomId))
            return true;
        // 多摄像头路径：room-{32位教室Id}-camera-{32位摄像头Id}。
        const string marker = "-camera-";
        if (rest.Length == 32 + marker.Length + 32 &&
            Guid.TryParseExact(rest[..32], "N", out roomId) &&
            rest.Slice(32, marker.Length).SequenceEqual(marker) &&
            Guid.TryParseExact(rest[(32 + marker.Length)..], "N", out var parsedCameraId))
        {
            cameraId = parsedCameraId;
            return true;
        }
        return false;
    }

    /// <summary>校验路径对应的教室或摄像头确实配置了可用 RTSP 地址。</summary>
    private static async Task<bool> IsAuthorizedCameraPathAsync(
        ControlDbContext db, Guid roomId, Guid? cameraId, CancellationToken cancellationToken)
    {
        if (cameraId is { } id)
        {
            return await db.RoomCameras.AsNoTracking().AnyAsync(
                camera => camera.Id == id && camera.RoomId == roomId && camera.RtspUrl != string.Empty,
                cancellationToken);
        }
        return await db.Rooms.AsNoTracking().AnyAsync(
            room => room.Id == roomId &&
                ((room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0) ||
                 db.RoomCameras.Any(camera => camera.RoomId == roomId && camera.RtspUrl != string.Empty)),
            cancellationToken);
    }

    /// <summary>MediaMTX 鉴权回调提交的请求体，包含用户名密码或查询串中的播放令牌及目标路径/动作。</summary>
    private sealed record MediaMtxAuthRequest(
        string? User,
        string? Password,
        string? Action,
        string? Path,
        string? Protocol,
        string? Query,
        string? Ip);

    /// <summary>就绪检查：数据库不可连接返回 503；数据库所在磁盘剩余空间低于配置阈值也返回 503；无法判断磁盘时仍视为就绪。</summary>
    private static async Task<IResult> CheckReadyAsync(
        ControlDbContext db,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Database unavailable");
        }

        var minimumFreeMb = configuration.GetValue("Diagnostics:MinimumFreeDiskMegabytes", 512);
        var dataSource = db.Database.GetDbConnection().DataSource;
        if (minimumFreeMb > 0 && DiskSpace.TryGetFreeBytes(dataSource, out var freeBytes))
        {
            if (freeBytes < minimumFreeMb * 1024L * 1024L)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Low disk space",
                    detail: $"数据库所在磁盘剩余空间不足 {minimumFreeMb} MB。");
            }

            // 匿名就绪探针只返回状态，不暴露服务器磁盘容量细节。
            return Results.Ok(new
            {
                status = "ok",
                database = "ok",
                disk = "ok"
            });
        }

        // 内存库或无法读取磁盘信息时，不把磁盘作为就绪条件。
        return Results.Ok(new { status = "ok", database = "ok", disk = "unknown" });
    }
}
