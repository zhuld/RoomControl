using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using RoomControl.Api.Contracts;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>登录、会话与密码接口；公开端点单独限流，其余继承 API 分组策略。</summary>
internal static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapPublicAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/accounts", (UserService userService) =>
            Results.Ok(userService.GetLoginAccounts())).AllowAnonymous().RequireRateLimiting("accounts");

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

            var authResult = userService.Authenticate(request.Username, request.Password);
            if (authResult is null)
            {
                await loginThrottle.RecordFailureAsync(request.Username, context.RequestAborted);
                return Results.Unauthorized();
            }

            await loginThrottle.ResetAsync(request.Username, context.RequestAborted);
            var (role, username, securityStamp) = authResult.Value;
            // 登录成功后当前请求尚未带上身份，把账号交给审计日志记录到对象栏。
            context.Items[AuditLogAuthTarget.UsernameItemKey] = username;
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, username),
                new(ClaimTypes.Role, role.ToName()),
                new(UserService.SecurityStampClaimType, securityStamp),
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
