using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;
using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>验证远程网关命令在不确定结果时不会自动重试。</summary>
public sealed class RemoteControllerGatewayTests
{
    [Fact]
    public async Task SendDigitalPulse_DoesNotRetryWhenGatewayReturnsUnavailable()
    {
        var handler = new RecordingHandler(HttpStatusCode.ServiceUnavailable);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var gateway = new RemoteControllerGateway(
            client,
            NullLogger<RemoteControllerGateway>.Instance);

        await Assert.ThrowsAsync<ControllerNotConnectedException>(
            () => gateway.SendDigitalPulseAsync(Guid.NewGuid(), 5, CancellationToken.None));

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.EndsWith("/pulse", handler.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotRecovery_MarksControllersMissingFromSnapshotOffline()
    {
        var controllerId = Guid.NewGuid();
        var handler = new SnapshotRecoveryHandler(controllerId);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var gateway = new RemoteControllerGateway(
            client,
            NullLogger<RemoteControllerGateway>.Instance);
        var disconnected = new TaskCompletionSource<GatewayConnectionEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.ConnectionChanged += connection =>
        {
            if (connection.ControllerId == controllerId && !connection.IsOnline)
            {
                disconnected.TrySetResult(connection);
            }

            return Task.CompletedTask;
        };

        await gateway.StartAsync(CancellationToken.None);
        await gateway.ApplyAsync(
            [new ControllerEndpoint(controllerId, "crestron-cip", "127.0.0.1", 41794, 3)],
            CancellationToken.None);

        var connection = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("控制器已从独立网关配置中移除。", connection.Error);
        await gateway.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OfflineSnapshot_DoesNotReplayStaleJoinValues()
    {
        var controllerId = Guid.NewGuid();
        var handler = new OfflineSnapshotHandler(controllerId);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var gateway = new RemoteControllerGateway(
            client,
            NullLogger<RemoteControllerGateway>.Instance);
        var joinUpdateCount = 0;
        var refreshCount = 0;
        gateway.JoinUpdated += (_, _) =>
        {
            Interlocked.Increment(ref joinUpdateCount);
            return Task.CompletedTask;
        };
        gateway.StateRefreshCompleted += (_, _) =>
        {
            Interlocked.Increment(ref refreshCount);
            return Task.CompletedTask;
        };

        await gateway.StartAsync(CancellationToken.None);
        await gateway.ApplyAsync(
            [new ControllerEndpoint(controllerId, "crestron-cip", "127.0.0.1", 41794, 3)],
            CancellationToken.None);
        await handler.RefreshRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, joinUpdateCount);
        Assert.Equal(0, refreshCount);
        await gateway.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SendDigitalPulse_DoesNotTreatGatewayAuthorizationFailureAsOffline()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var gateway = new RemoteControllerGateway(
            client,
            NullLogger<RemoteControllerGateway>.Instance);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => gateway.SendDigitalPulseAsync(Guid.NewGuid(), 5, CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Equal(1, handler.RequestCount);
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Method = request.Method;
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(statusCode));
        }
    }

    private sealed class SnapshotRecoveryHandler(Guid controllerId) : HttpMessageHandler
    {
        private int _snapshotCount;
        private int _eventCount;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/snapshot", StringComparison.Ordinal))
            {
                var snapshot = Interlocked.Increment(ref _snapshotCount) == 1
                    ? new ControllerGatewaySnapshot(
                        10,
                        [
                            new ControllerGatewayStateSnapshot(
                                controllerId,
                                true,
                                null,
                                [],
                                [])
                        ])
                    : new ControllerGatewaySnapshot(11, []);
                return Task.FromResult(JsonResponse(snapshot));
            }

            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                var batch = Interlocked.Increment(ref _eventCount) == 1
                    ? new ControllerGatewayEventBatch(true, null, [])
                    : new ControllerGatewayEventBatch(false, null, []);
                return Task.FromResult(JsonResponse(batch));
            }

            return Task.FromResult(new HttpResponseMessage(
                path.EndsWith("/refresh", StringComparison.Ordinal)
                    ? HttpStatusCode.Accepted
                    : HttpStatusCode.NoContent));
        }

        private static HttpResponseMessage JsonResponse<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private sealed class OfflineSnapshotHandler(Guid controllerId) : HttpMessageHandler
    {
        public TaskCompletionSource RefreshRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/snapshot", StringComparison.Ordinal))
            {
                var snapshot = new ControllerGatewaySnapshot(
                    5,
                    [
                        new ControllerGatewayStateSnapshot(
                            controllerId,
                            false,
                            "offline",
                            [new AdapterJoinUpdate(5, true)],
                            [5])
                    ]);
                return Task.FromResult(JsonResponse(snapshot));
            }

            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(new ControllerGatewayEventBatch(false, null, [])));
            }

            if (path.EndsWith("/refresh", StringComparison.Ordinal))
            {
                RefreshRequested.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }

        private static HttpResponseMessage JsonResponse<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
