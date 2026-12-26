using System.Security.Claims;
using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义User Endpoints相关的 HTTP API。</summary>
internal static class UserEndpoints
{
    /// <summary>注册User Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/users", (UserService userService) =>
        {
            // users：保存users值。
            var users = userService.GetUsers();
            return Results.Ok(users);
        }).RequireAuthorization("AdminOnly");

        api.MapPost("/users", (
            CreateUserRequest request,
            UserService userService) =>
        {
            // created：保存created值。
            var created = userService.CreateUser(request);
            return Results.Created($"/api/users/{created.Id}", created);
        }).RequireAuthorization("AdminOnly");

        api.MapPut("/users/{id:guid}", (
            Guid id,
            UpdateUserRequest request,
            UserService userService,
            ClaimsPrincipal currentUser) =>
        {
            // username：保存username值。
            var username = currentUser.Identity?.Name ?? string.Empty;
            // updated：保存updated值。
            var updated = userService.UpdateUser(id, request, username);
            if (updated is null)
            {
                return EndpointHelpers.UserNotFound();
            }
            return Results.Ok(updated);
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/users/{id:guid}", (
            Guid id,
            UserService userService,
            ClaimsPrincipal currentUser) =>
        {
            // username：保存username值。
            var username = currentUser.Identity?.Name ?? string.Empty;
            // deleted：保存deleted值。
            var deleted = userService.DeleteUser(id, username);
            if (!deleted)
            {
                return EndpointHelpers.UserNotFound();
            }
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // api：保存api值。
        return api;
    }
}
