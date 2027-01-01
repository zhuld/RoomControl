using System.Security.Claims;
using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>管理员维护系统账号的接口（列表、新建、修改与删除），全部要求 <c>AdminOnly</c>。</summary>
internal static class UserEndpoints
{
    /// <summary>注册账号管理端点，全部要求管理员角色；写操作把当前管理员用户名传给服务层做审计。</summary>
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder api)
    {
        // GET /api/users：管理员查询全部账号。
        api.MapGet("/users", (UserService userService) =>
        {
            var users = userService.GetUsers();
            return Results.Ok(users);
        }).RequireAuthorization("AdminOnly");

        // POST /api/users：管理员新建账号，返回 201 及新账号 Id 位置。
        api.MapPost("/users", (
            CreateUserRequest request,
            UserService userService) =>
        {
            var created = userService.CreateUser(request);
            return Results.Created($"/api/users/{created.Id}", created);
        }).RequireAuthorization("AdminOnly");

        // PUT /api/users/{id}：管理员修改账号；用户不存在返回带中文提示的 404。
        api.MapPut("/users/{id:guid}", (
            Guid id,
            UpdateUserRequest request,
            UserService userService,
            ClaimsPrincipal currentUser) =>
        {
            var username = currentUser.Identity?.Name ?? string.Empty;
            var updated = userService.UpdateUser(id, request, username);
            if (updated is null)
            {
                return ControllerEndpointSupport.UserNotFound();
            }
            return Results.Ok(updated);
        }).RequireAuthorization("AdminOnly");

        // DELETE /api/users/{id}：管理员删除账号；不存在返回 404，成功返回 204。
        api.MapDelete("/users/{id:guid}", (
            Guid id,
            UserService userService,
            ClaimsPrincipal currentUser) =>
        {
            var username = currentUser.Identity?.Name ?? string.Empty;
            var deleted = userService.DeleteUser(id, username);
            if (!deleted)
            {
                return ControllerEndpointSupport.UserNotFound();
            }
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        return api;
    }
}
