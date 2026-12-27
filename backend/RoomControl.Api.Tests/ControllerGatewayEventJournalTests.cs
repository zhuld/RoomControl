using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>验证独立网关配置移除与晚到状态事件不会产生陈旧状态。</summary>
public sealed class ControllerGatewayEventJournalTests
{
    [Fact]
    public async Task RemovedController_EmitsOfflineAndIgnoresLateEvents()
    {
        var controllerId = Guid.NewGuid();
        var gateway = new TestGateway();
        var journal = new ControllerGatewayEventJournal();
        journal.Attach(gateway);
        journal.RegisterControllers(
            [new ControllerEndpoint(controllerId, "crestron-cip", "127.0.0.1", 41794, 3)]);

        await gateway.ReportConnectionAsync(new GatewayConnectionEvent(controllerId, true, null));
        journal.RegisterControllers([]);
        await gateway.ReportConnectionAsync(new GatewayConnectionEvent(controllerId, false, "stopped"));

        var batch = journal.GetEvents(after: 0);
        var events = batch.Events.ToArray();

        Assert.False(batch.SnapshotRequired);
        Assert.Empty(journal.GetSnapshot().Controllers);
        Assert.Equal(2, events.Length);
        Assert.True(events[0].IsOnline);
        Assert.False(events[1].IsOnline);
        Assert.Equal("网关配置已移除。", events[1].Error);
    }

    private sealed class TestGateway : IControllerGateway
    {
        public event Func<Guid, AdapterJoinUpdate, Task>? JoinUpdated
        {
            add { }
            remove { }
        }

        public event Func<Guid, IReadOnlyCollection<int>, Task>? StateRefreshCompleted
        {
            add { }
            remove { }
        }

        public event Func<Guid, AdapterTrafficFrame, Task>? TrafficRecorded
        {
            add { }
            remove { }
        }

        public event Func<GatewayConnectionEvent, Task>? ConnectionChanged;

        public event Func<Guid, string, Task>? ActivityRecorded
        {
            add { }
            remove { }
        }

        public bool IsConnected(Guid controllerId) => false;

        public Task ApplyAsync(
            IReadOnlyCollection<ControllerEndpoint> controllers,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RequestStateRefreshAsync(Guid controllerId, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SendDigitalPulseAsync(Guid controllerId, int joinNumber, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SendAnalogAsync(
            Guid controllerId,
            int joinNumber,
            ushort value,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendSerialAsync(
            Guid controllerId,
            int joinNumber,
            string value,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task ReportConnectionAsync(GatewayConnectionEvent connection) =>
            ConnectionChanged is { } handler ? handler(connection) : Task.CompletedTask;
    }
}
