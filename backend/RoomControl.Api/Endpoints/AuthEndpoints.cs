using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>登录、会话与密码接口；公开端点单独限流，其余继承 API 分组策略。</summary>
internal static class AuthEndpoints
{
    /// <summary>注册匿名登录端点（单独使用 <c>login</c> 限流策略），登录成功写入 Cookie 会话。</summary>
    public static IEndpointRouteBuilder MapPublicAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // POST /api/auth/login：匿名访问；锁定、账号或密码错误均返回 401 不暴露原因，成功清除失败计数并签发 Cookie，返回 204。
        app.MapPost("/api/auth/login", async (
            LoginRequest request,
            UserService userService,
            LoginThrottle loginThrottle,
            HttpContext context) =>
        {
            // 同一账号的登录尝试串行执行：锁定检查、密码校验与结果记录之间不会被并发请求穿透。
            using var attempt = await loginThrottle.TryBeginAttemptAsync(
                request.Username, context.RequestAborted);
            if (attempt is null)
            {
                return Results.Unauthorized();
            }

            var authResult = userService.Authenticate(request.Username, request.Password);
            if (authResult is null)
            {
                // 失败计数不随请求取消而丢失，避免客户端主动断开绕过账号限流。
                await attempt.RecordFailureAsync(CancellationToken.None);
                return Results.Unauthorized();
            }

            await attempt.RecordSuccessAsync(CancellationToken.None);
            var (role, username, securityStamp, userId) = authResult.Value;
            // 登录成功后当前请求尚未带上身份，把账号交给审计日志记录到对象栏。
            context.Items[AuditLogAuthTarget.UsernameItemKey] = username;
            // 会话声明包含账号、用户 Id、角色名与安全戳；安全戳变更后既有 Cookie 会失效。
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, username),
                new(ClaimTypes.NameIdentifier, userId.ToString()),
                new(ClaimTypes.Role, role.ToName()),
                new(UserService.SecurityStampClaimType, securityStamp),
                // 记录签发时间，每次请求复核绝对会话寿命时使用；滑动续期不会刷新该时间。
                new(UserService.SessionIssuedClaimType,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
            };
            var identity = new ClaimsIdentity(
                claims,
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity));
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("login");


        return app;
    }

    /// <summary>在需要登录的 <c>/api</c> 分组下注册会话、界面偏好与修改密码端点。</summary>
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder api)
    {
        // POST /api/auth/logout：需已登录；轮换安全戳吊销该账号全部会话并清除 Cookie，返回 204。
        api.MapPost("/auth/logout", async (HttpContext context, UserService userService) =>
        {
            var username = context.User.Identity?.Name;
            if (!string.IsNullOrWhiteSpace(username))
            {
                userService.RevokeSessions(username!);
            }

            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        // GET /api/auth/me：需已登录；返回当前用户名与角色（缺少 role 声明时按 viewer 处理）。
        api.MapGet("/auth/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            username = user.Identity?.Name,
            role = user.FindFirst(ClaimTypes.Role)?.Value ?? "viewer",
        }));

        // GET /api/auth/ui-preferences：需已登录；按当前账号读取界面偏好 JSON，未保存过时返回 null。
        api.MapGet("/auth/ui-preferences", async (
            ClaimsPrincipal user,
            IDbContextFactory<ControlDbContext> dbFactory,
            CancellationToken cancellationToken) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var username = user.Identity?.Name ?? string.Empty;
            var preferences = await db.Users
                .Where(account => account.Username == username)
                .Select(account => account.UiPreferencesJson)
                .SingleOrDefaultAsync(cancellationToken);
            if (preferences is null)
            {
                return Results.Ok(new { preferences = (JsonElement?)null });
            }

            // 解析为独立 JsonElement 克隆，避免响应写出前 JsonDocument 被释放。
            using var document = JsonDocument.Parse(preferences);
            return Results.Ok(new { preferences = (JsonElement?)document.RootElement.Clone() });
        });

        // PUT /api/auth/ui-preferences：需已登录；仅接受 8 KiB 以内的 JSON 对象，账号不存在返回 401，成功返回 204。
        api.MapPut("/auth/ui-preferences", async (
            UpdateUiPreferencesRequest request,
            ClaimsPrincipal user,
            IDbContextFactory<ControlDbContext> dbFactory,
            CancellationToken cancellationToken) =>
        {
            if (request.Preferences.ValueKind != JsonValueKind.Object ||
                Encoding.UTF8.GetByteCount(request.Preferences.GetRawText()) > 8192)
            {
                return Results.BadRequest(new { detail = "界面偏好必须是 8 KiB 以内的 JSON 对象。" });
            }

            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var username = user.Identity?.Name ?? string.Empty;
            var account = await db.Users.SingleOrDefaultAsync(
                item => item.Username == username,
                cancellationToken);
            if (account is null)
            {
                return Results.Unauthorized();
            }

            account.UiPreferencesJson = request.Preferences.GetRawText();
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        });

        // POST /api/auth/change-password：需已登录；原密码错误或账号被禁用时返回 400，成功返回 204。
        api.MapPost("/auth/change-password", async (
            ChangePasswordRequest request,
            UserService userService,
            ClaimsPrincipal user) =>
        {
            var username = user.Identity?.Name ?? string.Empty;
            if (userService.ChangePassword(username, request.OldPassword, request.NewPassword))
            {
                return Results.NoContent();
            }
            return Results.BadRequest(new { detail = "原密码不正确或账号已被禁用。" });
        });

        return api;
    }
}
