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
    /// <summary>注册Public Auth Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapPublicAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/login", async (
            LoginRequest request,
            UserService userService,
            LoginThrottle loginThrottle,
            HttpContext context) =>
        {
            // 锁定期间返回与凭据错误一致的 401，避免暴露账号是否存在或已触发锁定。
            if (await loginThrottle.IsBlockedAsync(request.Username, context.RequestAborted))
            {
                return Results.Unauthorized();
            }

            // authResult：保存操作结果。
            var authResult = userService.Authenticate(request.Username, request.Password);
            if (authResult is null)
            {
                await loginThrottle.RecordFailureAsync(request.Username, context.RequestAborted);
                return Results.Unauthorized();
            }

            await loginThrottle.ResetAsync(request.Username, context.RequestAborted);
            var (role, username, securityStamp, userId) = authResult.Value;
            // 登录成功后当前请求尚未带上身份，把账号交给审计日志记录到对象栏。
            context.Items[AuditLogAuthTarget.UsernameItemKey] = username;
            // claims：保存claims值。
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, username),
                new(ClaimTypes.NameIdentifier, userId.ToString()),
                new(ClaimTypes.Role, role.ToName()),
                new(UserService.SecurityStampClaimType, securityStamp),
            };
            // identity：保存identity值。
            var identity = new ClaimsIdentity(
                claims,
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity));
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("login");


        // app：保存app值。
        return app;
    }

    /// <summary>注册Auth Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapPost("/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        api.MapGet("/auth/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            username = user.Identity?.Name,
            role = user.FindFirst(ClaimTypes.Role)?.Value ?? "viewer",
        }));

        api.MapGet("/auth/ui-preferences", async (
            ClaimsPrincipal user,
            IDbContextFactory<ControlDbContext> dbFactory,
            CancellationToken cancellationToken) =>
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // username：保存username值。
            var username = user.Identity?.Name ?? string.Empty;
            // preferences：保存preferences值。
            var preferences = await db.Users
                .Where(account => account.Username == username)
                .Select(account => account.UiPreferencesJson)
                .SingleOrDefaultAsync(cancellationToken);
            if (preferences is null)
            {
                return Results.Ok(new { preferences = (JsonElement?)null });
            }

            // document：已解析的结构化文档。
            using var document = JsonDocument.Parse(preferences);
            return Results.Ok(new { preferences = (JsonElement?)document.RootElement.Clone() });
        });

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

            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // username：保存username值。
            var username = user.Identity?.Name ?? string.Empty;
            // account：保存account值。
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

        api.MapPost("/auth/change-password", async (
            ChangePasswordRequest request,
            UserService userService,
            ClaimsPrincipal user) =>
        {
            // username：保存username值。
            var username = user.Identity?.Name ?? string.Empty;
            if (userService.ChangePassword(username, request.OldPassword, request.NewPassword))
            {
                return Results.NoContent();
            }
            return Results.BadRequest(new { detail = "原密码不正确或账号已被禁用。" });
        });

        // api：保存api值。
        return api;
    }
}
