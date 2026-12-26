using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using RoomControl.Api.Hubs;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>一条已格式化的中控通讯记录，供管理员通讯监视面板显示。</summary>
public sealed record ControllerTrafficEntry(
    Guid ControllerId,
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Direction,
    string Summary,
    string Hex);

/// <summary>
/// 缓存中控最近收发的原始报文，并异步推送给订阅该中控的管理员。
/// 记录与推送解耦，避免逐帧广播拖慢设备读写循环。
/// </summary>
public sealed class ControllerTrafficMonitor : BackgroundService
{
    /// <summary>编译时常量；初始化值为 200。</summary>
    private const int MaxRetainedEntries = 200;
    /// <summary>编译时常量；初始化值为 2_048。</summary>
    private const int MaxPendingBroadcasts = 2_048;
    /// <summary>编译时常量；初始化值为 "controller-traffic:"。</summary>
    private const string GroupPrefix = "controller-traffic:";
    /// <summary>连接生命周期记录的方向标记，前端据此与原始收发区分。</summary>
    public const string EventDirection = "event";

    /// <summary>保存所属实例的hub Context状态。</summary>
    private readonly IHubContext<ControlHub> _hubContext;
    /// <summary>保存所属实例的logger状态。</summary>
    private readonly ILogger<ControllerTrafficMonitor> _logger;
    private readonly ConcurrentDictionary<Guid, TrafficBuffer> _buffers = new();
    /// <summary>保存所属实例的pending状态。</summary>
    private readonly Channel<ControllerTrafficEntry> _pending =
        Channel.CreateBounded<ControllerTrafficEntry>(
            new BoundedChannelOptions(MaxPendingBroadcasts)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
    /// <summary>保存所属实例的sequence状态。</summary>
    private long _sequence;

    /// <summary>执行Controller Traffic Monitor的具体处理。</summary>
    public ControllerTrafficMonitor(
        IHubContext<ControlHub> hubContext,
        ILogger<ControllerTrafficMonitor> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    /// <summary>执行Group Name的具体处理。</summary>
    public static string GroupName(Guid controllerId) => $"{GroupPrefix}{controllerId}";

    /// <summary>记录一帧原始通讯；内存缓冲用于新打开面板时回填最近记录。</summary>
    public void Record(Guid controllerId, AdapterTrafficFrame frame)
    {
        if (frame.Data.Length == 0)
        {
            return;
        }

        RecordEntry(
            controllerId,
            frame.Direction == AdapterTrafficDirection.Sent ? "out" : "in",
            CipProtocolCodec.DescribeRaw(frame.Data),
            FormatHex(frame.Data));
    }

    /// <summary>记录一条中控连接生命周期事件（开始连接、已连接、超时、断开等），与原始报文共用缓存与推送。</summary>
    public void RecordEvent(Guid controllerId, string summary) =>
        RecordEntry(controllerId, EventDirection, summary, string.Empty);

    /// <summary>按时间顺序返回该中控最近保留的通讯记录。</summary>
    public IReadOnlyList<ControllerTrafficEntry> GetRecent(Guid controllerId) =>
        _buffers.TryGetValue(controllerId, out var buffer) ? buffer.Snapshot() : [];

    /// <summary>中控删除后丢弃缓存，避免诊断数据长期驻留。</summary>
    public void Remove(Guid controllerId) => _buffers.TryRemove(controllerId, out _);

    /// <summary>执行Record Entry的具体处理。</summary>
    private void RecordEntry(Guid controllerId, string direction, string summary, string hex)
    {
        // entry：新创建的 集合或映射中的单个条目。
        var entry = new ControllerTrafficEntry(
            controllerId,
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.UtcNow,
            direction,
            summary,
            hex);

        _buffers.GetOrAdd(controllerId, _ => new TrafficBuffer(MaxRetainedEntries)).Add(entry);
        _pending.Writer.TryWrite(entry);
    }

    /// <summary>执行执行Execute处理。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var entry in _pending.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await _hubContext.Clients.Group(GroupName(entry.ControllerId))
                        .SendAsync("controllerTraffic", entry, CancellationToken.None);
                }
                // exception：当前捕获并用于诊断的异常对象。
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "Failed to broadcast controller traffic for {ControllerId}.",
                        entry.ControllerId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>执行Format Hex的具体处理。</summary>
    private static string FormatHex(ReadOnlySpan<byte> data)
    {
        // builder：新创建的 用于配置或构造对象的生成器。
        var builder = new StringBuilder(data.Length * 3);
        // index：循环使用的局部状态或迭代变量。
        for (var index = 0; index < data.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(' ');
            }

            builder.Append(data[index].ToString("X2"));
        }

        return builder.ToString();
    }

    /// <summary>表示Traffic Buffer相关的数据和职责。</summary>
    /// <summary>执行Traffic Buffer的具体处理。</summary>
    private sealed class TrafficBuffer(int capacity)
    {
        /// <summary>保存所属实例的entries状态。</summary>
        private readonly Queue<ControllerTrafficEntry> _entries = new();
        /// <summary>保存所属实例的lock状态。</summary>
        private readonly Lock _lock = new();

        /// <summary>执行添加Add处理。</summary>
        public void Add(ControllerTrafficEntry entry)
        {
            lock (_lock)
            {
                _entries.Enqueue(entry);
                while (_entries.Count > capacity)
                {
                    _entries.Dequeue();
                }
            }
        }

        /// <summary>执行Snapshot的具体处理。</summary>
        public IReadOnlyList<ControllerTrafficEntry> Snapshot()
        {
            lock (_lock)
            {
                return _entries.ToArray();
            }
        }
    }
}
