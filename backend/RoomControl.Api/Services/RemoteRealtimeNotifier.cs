using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Json;

namespace RoomControl.Api.Services;

public sealed record RealtimePublishRequest(
    Guid? RoomId,
    Guid? ControllerId,
    string EventName,
    System.Text.Json.JsonElement Payload);

public sealed class RemoteRealtimeNotifier(HttpClient httpClient) : IRealtimeNotifier
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    public async Task PublishToRoomAsync(
        Guid roomId,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default)
    {
        await PublishAsync(new RealtimePublishRequest(
            roomId,
            null,
            eventName,
            System.Text.Json.JsonSerializer.SerializeToElement(payload, payload.GetType(), JsonOptions)),
            cancellationToken);
    }

    public async Task PublishToControllerTrafficAsync(
        Guid controllerId,
        ControllerTrafficEntry entry,
        CancellationToken cancellationToken = default)
    {
        await PublishAsync(new RealtimePublishRequest(
            null,
            controllerId,
            Realtime.RealtimeEvents.ControllerTraffic,
            System.Text.Json.JsonSerializer.SerializeToElement(entry, JsonOptions)),
            cancellationToken);
    }

    private async Task PublishAsync(RealtimePublishRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "internal/realtime/v1/publish",
            request,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
