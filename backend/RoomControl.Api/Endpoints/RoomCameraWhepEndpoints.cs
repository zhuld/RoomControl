using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>
/// 同源 WHEP 代理端点：前端只与本服务的会话地址交互，
/// 由服务端转发 SDP 到 MediaMTX，并把上游英文错误统一映射为中文。
/// </summary>
internal static class RoomCameraWhepEndpoints
{
    /// <summary>浏览器 SDP offer 最大长度（字节字符数），超过后拒绝请求。</summary>
    private const int MaxOfferChars = 128 * 1024;
    /// <summary>日志中记录的 MediaMTX 错误正文最大长度，避免异常响应撑大日志。</summary>
    private const int MaxLoggedErrorChars = 512;

    /// <summary>注册摄像头 WebRTC 同源代理端点。</summary>
    public static IEndpointRouteBuilder MapCameraWhepEndpoints(this IEndpointRouteBuilder api)
    {
        // POST /api/rooms/{roomId}/camera/whep：创建教室首个摄像头的 MediaMTX WHEP 会话。
        api.MapPost("/rooms/{roomId:guid}/camera/whep", (
                Guid roomId,
                HttpContext httpContext,
                ControlDbContext db,
                ICameraSecretProtector secretProtector,
                MediaMtxClient mediaMtx,
                MediaMtxPlaybackTokenStore playbackTokens,
                CameraWhepSessionStore sessions,
                ClaimsPrincipal user,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
                OpenAsync(roomId, null, httpContext, db, secretProtector, mediaMtx, playbackTokens, sessions,
                    user, loggerFactory, cancellationToken))
            .WithSummary("建立摄像头 WebRTC 播放会话")
            .Produces(StatusCodes.Status201Created)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status504GatewayTimeout)
            .RequireAuthorization("OperatorOrAdmin");

        // POST /api/rooms/{roomId}/cameras/{cameraId}/whep：创建指定摄像头的 MediaMTX WHEP 会话。
        api.MapPost("/rooms/{roomId:guid}/cameras/{cameraId:guid}/whep", (
                Guid roomId,
                Guid cameraId,
                HttpContext httpContext,
                ControlDbContext db,
                ICameraSecretProtector secretProtector,
                MediaMtxClient mediaMtx,
                MediaMtxPlaybackTokenStore playbackTokens,
                CameraWhepSessionStore sessions,
                ClaimsPrincipal user,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
                OpenAsync(roomId, cameraId, httpContext, db, secretProtector, mediaMtx, playbackTokens, sessions,
                    user, loggerFactory, cancellationToken))
            .WithSummary("建立指定摄像头 WebRTC 播放会话")
            .Produces(StatusCodes.Status201Created)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .Produces<CameraPlaybackErrorResponse>(StatusCodes.Status504GatewayTimeout)
            .RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/rooms/{roomId}/camera/whep/{sessionId}：关闭本地会话并转发 MediaMTX 清理。
        api.MapDelete("/rooms/{roomId:guid}/camera/whep/{sessionId}", CloseAsync)
            .WithSummary("关闭摄像头 WebRTC 播放会话")
            .Produces(StatusCodes.Status204NoContent)
            .RequireAuthorization("OperatorOrAdmin");

        // DELETE /api/rooms/{roomId}/cameras/{cameraId}/whep/{sessionId}：关闭指定摄像头播放会话。
        api.MapDelete("/rooms/{roomId:guid}/cameras/{cameraId:guid}/whep/{sessionId}", CloseAsync)
            .WithSummary("关闭指定摄像头 WebRTC 播放会话")
            .Produces(StatusCodes.Status204NoContent)
            .RequireAuthorization("OperatorOrAdmin");

        return api;
    }

    /// <summary>校验教室与摄像头配置、同步 MediaMTX 路径并转发 SDP offer，所有失败都以中文 JSON 返回。</summary>
    private static async Task<IResult> OpenAsync(
        Guid roomId,
        Guid? cameraId,
        HttpContext httpContext,
        ControlDbContext db,
        ICameraSecretProtector secretProtector,
        MediaMtxClient mediaMtx,
        MediaMtxPlaybackTokenStore playbackTokens,
        CameraWhepSessionStore sessions,
        ClaimsPrincipal user,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("CameraWhep");
        var room = await db.Rooms.AsNoTracking()
            .Include(item => item.Cameras)
            .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken);
        if (room is null)
        {
            return ErrorResult(new CameraPlaybackErrorResponse(
                "room_not_found", "教室不存在，可能已被删除。", false), StatusCodes.Status404NotFound);
        }

        RoomCamera? camera = null;
        if (cameraId is { } id)
        {
            camera = room.Cameras.SingleOrDefault(item => item.Id == id);
            if (camera is null)
            {
                return ErrorResult(new CameraPlaybackErrorResponse(
                    "camera_not_found", "摄像头不存在，可能已被删除。", false), StatusCodes.Status404NotFound);
            }
        }
        else
        {
            camera = RoomCameraResolver.First(room);
        }
        var rtspUrl = RoomCameraResolver.ResolveRtspUrl(room, camera);
        if (rtspUrl.Length == 0)
        {
            return ErrorResult(new CameraPlaybackErrorResponse(
                "camera_not_configured", "该教室还没有配置网络摄像头，请联系管理员在教室设备中完成配置。", false),
                StatusCodes.Status404NotFound);
        }

        var bodyText = await ReadLimitedBodyAsync(httpContext.Request.Body, MaxOfferChars, cancellationToken);
        if (string.IsNullOrWhiteSpace(bodyText) || !bodyText.Contains("v=0", StringComparison.Ordinal))
        {
            return ErrorResult(CameraPlaybackErrorMapper.InvalidOffer(), StatusCodes.Status400BadRequest);
        }

        var offerSdp = bodyText;

        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        var securityStamp = user.FindFirstValue(UserService.SecurityStampClaimType);
        if (!Guid.TryParse(userId, out var parsedUserId) || string.IsNullOrEmpty(securityStamp))
        {
            return Results.Unauthorized();
        }

        try
        {
            // 播放前确保 MediaMTX 路径存在且使用最新 RTSP 凭据；与旧跳转端点共用同一路径配置逻辑。
            await mediaMtx.SetPathAsync(
                room.Id,
                rtspUrl,
                RoomCameraResolver.ResolveUsername(room, camera),
                secretProtector.Unprotect(RoomCameraResolver.ResolvePassword(room, camera)),
                cancellationToken,
                cameraId);
            var playbackToken = playbackTokens.Issue(room.Id, parsedUserId, securityStamp);
            MediaMtxWhepResult whep;
            try
            {
                whep = await mediaMtx.CreateWhepSessionAsync(
                    room.Id, offerSdp, playbackToken, cancellationToken, cameraId);
            }
            catch
            {
                playbackTokens.Revoke(playbackToken);
                throw;
            }
            if ((int)whep.StatusCode is < 200 or >= 300)
            {
                playbackTokens.Revoke(playbackToken);
                logger.LogWarning(
                    "MediaMTX WHEP failed for room {RoomId} with HTTP {StatusCode}: {Body}",
                    roomId, (int)whep.StatusCode,
                    Truncate(MediaMtxProcessService.RedactCredentials(whep.ErrorBody), MaxLoggedErrorChars));
                var mapped = CameraPlaybackErrorMapper.FromMediaMtxResponse(whep.StatusCode, whep.ErrorBody);
                return ErrorResult(mapped, MappedStatusCode(mapped));
            }

            if (string.IsNullOrWhiteSpace(whep.AnswerSdp))
            {
                playbackTokens.Revoke(playbackToken);
                logger.LogWarning("MediaMTX WHEP returned empty SDP answer for room {RoomId}.", roomId);
                var invalid = CameraPlaybackErrorMapper.InvalidMediaMtxResponse();
                return ErrorResult(invalid, StatusCodes.Status503ServiceUnavailable);
            }

            // 仅向外暴露本地会话 Id 与同源 Location，不泄露 MediaMTX 上游地址和播放令牌。
            if (whep.SessionUrl is not null)
            {
                var sessionId = sessions.TryIssue(roomId, parsedUserId, whep.SessionUrl, out var evictedUrls);
                foreach (var evictedUrl in evictedUrls)
                {
                    try
                    {
                        await mediaMtx.CloseWhepSessionAsync(evictedUrl, cancellationToken);
                    }
                    catch (CameraUnavailableException)
                    {
                        // 淘汰旧会话失败不影响新会话播放；旧会话信息已从本地映射删除。
                    }
                }

                if (sessionId is null)
                {
                    playbackTokens.Revoke(playbackToken);
                    // 全局会话已满时关闭刚在上游建立的会话，避免遗留无法回收的 MediaMTX 会话。
                    try
                    {
                        await mediaMtx.CloseWhepSessionAsync(whep.SessionUrl, cancellationToken);
                    }
                    catch (CameraUnavailableException)
                    {
                        // 尽力清理失败不改变返回给前端的限流结果。
                    }
                    return ErrorResult(new CameraPlaybackErrorResponse(
                        "too_many_sessions",
                        "当前播放会话数量已达上限，请关闭其他教室画面后重试。",
                        true), StatusCodes.Status429TooManyRequests);
                }

                httpContext.Response.Headers.Location = cameraId is { } locationCameraId
                    ? $"/api/rooms/{roomId}/cameras/{locationCameraId}/whep/{sessionId}"
                    : $"/api/rooms/{roomId}/camera/whep/{sessionId}";
            }

            return Results.Text(whep.AnswerSdp, "application/sdp", Encoding.UTF8, StatusCodes.Status201Created);
        }
        catch (ConflictException error)
        {
            logger.LogWarning(error, "Playback token capacity reached for room {RoomId}.", roomId);
            return ErrorResult(new CameraPlaybackErrorResponse(
                "too_many_sessions", "当前播放会话数量已达上限，请稍后重试。", true),
                StatusCodes.Status429TooManyRequests);
        }
        catch (CameraUnavailableException error)
        {
            logger.LogWarning(error, "MediaMTX WHEP request failed for room {RoomId}.", roomId);
            var mapped = CameraPlaybackErrorMapper.FromMediaMtxException(error);
            return ErrorResult(mapped, MappedStatusCode(mapped));
        }
        catch (InvalidOperationException error)
        {
            logger.LogWarning(error, "MediaMTX WebRTC address is misconfigured while opening room {RoomId}.", roomId);
            return ErrorResult(new CameraPlaybackErrorResponse(
                "media_misconfigured",
                "视频服务地址配置无效，请联系管理员检查 MediaMTX 配置。",
                false), StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>按本地会话 Id 查找上游地址并尽力通知 MediaMTX 关闭会话。</summary>
    private static async Task<IResult> CloseAsync(
        Guid roomId,
        string sessionId,
        ClaimsPrincipal user,
        MediaMtxClient mediaMtx,
        CameraWhepSessionStore sessions,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // 会话只能由创建者本人或管理员关闭；无权限或已过期时按幂等成功返回，不泄露会话是否存在。
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
            !sessions.TryTake(roomId, userId, user.IsInRole(UserRoleExtensions.AdminName), sessionId, out var upstreamUrl) ||
            upstreamUrl is null)
        {
            return Results.NoContent();
        }

        try
        {
            await mediaMtx.CloseWhepSessionAsync(upstreamUrl, cancellationToken);
        }
        catch (CameraUnavailableException error)
        {
            loggerFactory.CreateLogger("CameraWhep")
                .LogWarning(error, "Failed to close MediaMTX WHEP session for room {RoomId}.", roomId);
        }

        return Results.NoContent();
    }

    /// <summary>读取请求体并在超长时返回空标记，由调用方按无效播放请求处理。</summary>
    private static async Task<string> ReadLimitedBodyAsync(Stream body, int maxChars, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var buffer = new char[maxChars + 1];
        var length = await reader.ReadBlockAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
        return length > maxChars ? string.Empty : new string(buffer, 0, length);
    }

    private static IResult ErrorResult(CameraPlaybackErrorResponse error, int statusCode) =>
        Results.Json(error, statusCode: statusCode);

    private static int MappedStatusCode(CameraPlaybackErrorResponse error) =>
        error.Code is "media_timeout" or "camera_stream_timeout"
            ? StatusCodes.Status504GatewayTimeout
            : StatusCodes.Status503ServiceUnavailable;

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }
}
