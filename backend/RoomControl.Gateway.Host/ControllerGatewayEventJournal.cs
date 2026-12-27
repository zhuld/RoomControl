using RoomControl.Gateway;

internal sealed class ControllerGatewayEventJournal
{
    private const int Capacity = 4096;
    private readonly object _sync = new();
    private readonly Queue<ControllerGatewayEvent> _events = new();
    private readonly Dictionary<Guid, ControllerState> _controllers = [];
    private long _sequence;

    public void Attach(IControllerGateway gateway)
    {
        gateway.JoinUpdated += (controllerId, update) =>
        {
            Publish(controllerId, ControllerGatewayEventKind.JoinUpdated, update: update);
            return Task.CompletedTask;
        };
        gateway.StateRefreshCompleted += (controllerId, reportedJoinNumbers) =>
        {
            Publish(
                controllerId,
                ControllerGatewayEventKind.StateRefreshCompleted,
                reportedJoinNumbers: reportedJoinNumbers);
            return Task.CompletedTask;
        };
        gateway.TrafficRecorded += (controllerId, traffic) =>
        {
            Publish(controllerId, ControllerGatewayEventKind.TrafficRecorded, traffic: traffic);
            return Task.CompletedTask;
        };
        gateway.ConnectionChanged += connection =>
        {
            Publish(
                connection.ControllerId,
                ControllerGatewayEventKind.ConnectionChanged,
                isOnline: connection.IsOnline,
                error: connection.Error);
            return Task.CompletedTask;
        };
        gateway.ActivityRecorded += (controllerId, activity) =>
        {
            Publish(controllerId, ControllerGatewayEventKind.ActivityRecorded, activity: activity);
            return Task.CompletedTask;
        };
    }

    public void RegisterControllers(IEnumerable<ControllerEndpoint> endpoints)
    {
        lock (_sync)
        {
            foreach (var endpoint in endpoints)
            {
                _controllers.TryAdd(endpoint.Id, new ControllerState(endpoint.Id));
            }

            var desired = endpoints.Select(endpoint => endpoint.Id).ToHashSet();
            foreach (var removedId in _controllers.Keys.Where(id => !desired.Contains(id)).ToArray())
            {
                var removed = _controllers[removedId];
                if (removed.IsOnline)
                {
                    _events.Enqueue(new ControllerGatewayEvent(
                        ++_sequence,
                        removedId,
                        ControllerGatewayEventKind.ConnectionChanged,
                        IsOnline: false,
                        Error: "网关配置已移除。"));
                    while (_events.Count > Capacity)
                    {
                        _events.Dequeue();
                    }
                }

                _controllers.Remove(removedId);
            }
        }
    }

    public ControllerGatewaySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return CreateSnapshot();
        }
    }

    public ControllerGatewayEventBatch GetEvents(long after)
    {
        lock (_sync)
        {
            if (after < 0 || after > _sequence ||
                (_events.Count > 0 && after < _events.Peek().Sequence - 1))
            {
                return new ControllerGatewayEventBatch(true, CreateSnapshot(), []);
            }

            return new ControllerGatewayEventBatch(
                false,
                null,
                _events.Where(item => item.Sequence > after).ToArray());
        }
    }

    private void Publish(
        Guid controllerId,
        ControllerGatewayEventKind kind,
        AdapterJoinUpdate? update = null,
        IReadOnlyCollection<int>? reportedJoinNumbers = null,
        AdapterTrafficFrame? traffic = null,
        bool? isOnline = null,
        string? error = null,
        string? activity = null)
    {
        lock (_sync)
        {
            if (!_controllers.TryGetValue(controllerId, out var state))
            {
                return;
            }

            switch (kind)
            {
                case ControllerGatewayEventKind.JoinUpdated when update is not null:
                    state.JoinUpdates[(update.Kind, update.JoinNumber)] = update;
                    if (update.Kind == AdapterJoinKind.Digital)
                    {
                        state.ReportedJoinNumbers.Add(update.JoinNumber);
                    }
                    break;
                case ControllerGatewayEventKind.StateRefreshCompleted when reportedJoinNumbers is not null:
                    state.ReportedJoinNumbers = reportedJoinNumbers.ToHashSet();
                    foreach (var staleDigitalJoin in state.JoinUpdates.Keys
                                 .Where(key => key.Kind == AdapterJoinKind.Digital &&
                                     !state.ReportedJoinNumbers.Contains(key.JoinNumber))
                                 .ToArray())
                    {
                        state.JoinUpdates.Remove(staleDigitalJoin);
                    }
                    break;
                case ControllerGatewayEventKind.ConnectionChanged:
                    state.IsOnline = isOnline ?? false;
                    state.Error = error;
                    break;
            }

            _events.Enqueue(new ControllerGatewayEvent(
                ++_sequence,
                controllerId,
                kind,
                update,
                reportedJoinNumbers?.ToArray(),
                traffic,
                isOnline,
                error,
                activity));
            while (_events.Count > Capacity)
            {
                _events.Dequeue();
            }
        }
    }

    private ControllerGatewaySnapshot CreateSnapshot() =>
        new(
            _sequence,
            _controllers.Values
                .Select(state => new ControllerGatewayStateSnapshot(
                    state.ControllerId,
                    state.IsOnline,
                    state.Error,
                    state.JoinUpdates.Values.ToArray(),
                    state.ReportedJoinNumbers.ToArray()))
                .ToArray());

    private sealed class ControllerState(Guid controllerId)
    {
        public Guid ControllerId { get; } = controllerId;
        public bool IsOnline { get; set; }
        public string? Error { get; set; }
        public Dictionary<(AdapterJoinKind Kind, int JoinNumber), AdapterJoinUpdate> JoinUpdates { get; } = [];
        public HashSet<int> ReportedJoinNumbers { get; set; } = [];
    }
}
