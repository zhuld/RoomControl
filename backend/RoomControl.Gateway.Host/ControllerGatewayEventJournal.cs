using RoomControl.Gateway;

/// <summary>
/// 控制器网关事件日志，记录设备连接状态、加入更新、状态刷新、流量与活动等事件。
/// </summary>
/// <remarks>
/// 使用固定容量的队列保存事件，超过容量时移除最旧事件；所有公共方法均为线程安全。
/// </remarks>
internal sealed class ControllerGatewayEventJournal
{
    /// <summary>事件队列最大容量，超过后移除最旧事件。</summary>
    private const int Capacity = 4096;

    /// <summary>同步锁，保护所有共享状态的线程安全。</summary>
    private readonly object _sync = new();

    /// <summary>事件队列，按先进先出顺序保存。</summary>
    private readonly Queue<ControllerGatewayEvent> _events = new();

    /// <summary>按控制器 ID 索引的控制器状态字典。</summary>
    private readonly Dictionary<Guid, ControllerState> _controllers = [];

    /// <summary>全局事件序列号。</summary>
    private long _sequence;

    /// <summary>
    /// 将事件日志附加到控制器网关，订阅各类设备事件回调。
    /// </summary>
    /// <param name="gateway">控制器网关实例。</param>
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

    /// <summary>
    /// 注册控制器列表：添加新控制器，移除已不在列表中的控制器并记录断线事件。
    /// </summary>
    /// <param name="endpoints">控制器端点集合。</param>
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

    /// <summary>
    /// 获取所有控制器的当前快照。
    /// </summary>
    /// <returns>控制器网关快照。</returns>
    public ControllerGatewaySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return CreateSnapshot();
        }
    }

    /// <summary>
    /// 获取指定序列号之后的控制器网关事件批次。
    /// </summary>
    /// <param name="after">起始序列号（不包含）。</param>
    /// <returns>事件批次，包含是否重置标志、快照和事件列表。</returns>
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

    /// <summary>
    /// 发布一个控制器网关事件，并更新相应的控制器状态。
    /// </summary>
    /// <param name="controllerId">控制器 ID。</param>
    /// <param name="kind">事件种类。</param>
    /// <param name="update">加入更新信息（JoinUpdated 事件使用）。</param>
    /// <param name="reportedJoinNumbers">已上报的 Join 号集合（StateRefreshCompleted 事件使用）。</param>
    /// <param name="traffic">流量帧信息（TrafficRecorded 事件使用）。</param>
    /// <param name="isOnline">是否在线（ConnectionChanged 事件使用）。</param>
    /// <param name="error">错误信息（ConnectionChanged 事件使用）。</param>
    /// <param name="activity">活动信息（ActivityRecorded 事件使用）。</param>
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

    /// <summary>
    /// 创建当前所有控制器的快照副本。
    /// </summary>
    /// <returns>控制器网关快照。</returns>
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

    /// <summary>
    /// 控制器状态跟踪辅助类。
    /// </summary>
    /// <param name="controllerId">控制器 ID。</param>
    private sealed class ControllerState(Guid controllerId)
    {
        /// <summary>控制器 ID。</summary>
        public Guid ControllerId { get; } = controllerId;

        /// <summary>是否在线。</summary>
        public bool IsOnline { get; set; }

        /// <summary>最后一次错误信息。</summary>
        public string? Error { get; set; }

        /// <summary>按 (JoinKind, JoinNumber) 索引的加入更新。</summary>
        public Dictionary<(AdapterJoinKind Kind, int JoinNumber), AdapterJoinUpdate> JoinUpdates { get; } = [];

        /// <summary>已上报的 Join 号集合。</summary>
        public HashSet<int> ReportedJoinNumbers { get; set; } = [];
    }
}
