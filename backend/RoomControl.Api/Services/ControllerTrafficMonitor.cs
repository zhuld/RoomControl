using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using RoomControl.Api.Hubs;
using RoomControl.Api.Integrations;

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
    private const int MaxRetainedEntries = 200;
    private const int MaxPendingBroadcasts = 2_048;
    private const string GroupPrefix = "controller-traffic:";
    /// <summary>连接生命周期记录的方向标记，前端据此与原始收发区分。</summary>
    public const string EventDirection = "event";

    private readonly IHubContext<ControlHub> _hubContext;
    private readonly ILogger<ControllerTrafficMonitor> _logger;
    private readonly ConcurrentDictionary<Guid, TrafficBuffer> _buffers = new();
    private readonly Channel<ControllerTrafficEntry> _pending =
        Channel.CreateBounded<ControllerTrafficEntry>(
            new BoundedChannelOptions(MaxPendingBroadcasts)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
    private long _sequence;

    public ControllerTrafficMonitor(
        IHubContext<ControlHub> hubContext,
        ILogger<ControllerTrafficMonitor> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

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

    private void RecordEntry(Guid controllerId, string direction, string summary, string hex)
    {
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

    private static string FormatHex(ReadOnlySpan<byte> data)
    {
        var builder = new StringBuilder(data.Length * 3);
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

    private sealed class TrafficBuffer(int capacity)
    {
        private readonly Queue<ControllerTrafficEntry> _entries = new();
        private readonly Lock _lock = new();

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

        public IReadOnlyList<ControllerTrafficEntry> Snapshot()
        {
            lock (_lock)
            {
                return _entries.ToArray();
            }
        }
    }
}
