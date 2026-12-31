using System.Net;
using System.Net.Http.Json;
using RoomControl.Api.Contracts;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

public sealed class RemoteMediaServiceTests
{
    [Fact]
    public async Task RoomMutationBlocksConcurrentRemoteRecordingStart()
    {
        var handler = new CommandHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5092/") };
        using var coordinator = new MediaOperationCoordinator();
        var media = new RemoteMediaService(http, coordinator);
        var roomId = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var mutation = coordinator.RunExclusiveAsync(async () =>
        {
            await media.TrashRoomsAsync([roomId], CancellationToken.None);
            entered.SetResult();
            await release.Task;
            return true;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var start = media.StartAsync(roomId, "admin", Guid.NewGuid(), "test-relay-token", CancellationToken.None);
        Assert.False(start.IsCompleted);
        Assert.Equal(1, handler.CallCount);
        release.SetResult();
        await mutation;
        await start;
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task SnapshotFailureDoesNotDeleteExistingDestination()
    {
        var path = Path.Combine(Path.GetTempPath(), $"roomcontrol-backup-{Guid.NewGuid():N}.db");
        await File.WriteAllTextAsync(path, "existing");
        try
        {
            using var http = new HttpClient(new CommandHandler()) { BaseAddress = new Uri("http://127.0.0.1:5092/") };
            using var coordinator = new MediaOperationCoordinator();
            var media = new RemoteMediaService(http, coordinator);
            await Assert.ThrowsAsync<IOException>(() => media.SaveSnapshotAsync(path, CancellationToken.None));
            Assert.Equal("existing", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class CommandHandler : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) };
            var command = await request.Content!.ReadFromJsonAsync<MediaHostCommand>(cancellationToken);
            object result = command?.Operation switch
            {
                "trash-rooms" => true,
                "start" => new CameraRecordingStatusResponse(false, null, null, []),
                _ => throw new InvalidOperationException("Unexpected operation.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
}
