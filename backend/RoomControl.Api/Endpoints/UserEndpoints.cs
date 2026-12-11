using System.Security.Claims;
using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

internal static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/users", (UserService userService) =>
        {
            var users = userService.GetUsers();
            return Results.Ok(users);
        }).RequireAuthorization("AdminOnly");

        api.MapPost("/users", (
            CreateUserRequest request,
            UserService userService) =>
        {
            var created = userService.CreateUser(request);
            return Results.Created($"/api/users/{created.Id}", created);
        }).RequireAuthorization("AdminOnly");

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
                return EndpointHelpers.UserNotFound();
            }
            return Results.Ok(updated);
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/users/{id:guid}", (
            Guid id,
            UserService userService,
            ClaimsPrincipal currentUser) =>
        {
            var username = currentUser.Identity?.Name ?? string.Empty;
            var deleted = userService.DeleteUser(id, username);
            if (!deleted)
            {
                return EndpointHelpers.UserNotFound();
            }
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        return api;
    }
}

