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
    /// <summary>每个中控在内存中保留的最近通讯条数。</summary>
    private const int MaxRetainedEntries = 200;
    /// <summary>待广播队列容量；队列满时丢弃最旧条目，避免拖慢设备读写循环。</summary>
    private const int MaxPendingBroadcasts = 2_048;
    /// <summary>每个中控对应 SignalR 订阅组的前缀。</summary>
    private const string GroupPrefix = "controller-traffic:";
    /// <summary>连接生命周期记录的方向标记，前端据此与原始收发区分。</summary>
    public const string EventDirection = "event";

    /// <summary>用于向订阅管理员推送通讯记录的 SignalR Hub 上下文。</summary>
    private readonly IHubContext<ControlHub> _hubContext;
    /// <summary>日志记录器。</summary>
    private readonly ILogger<ControllerTrafficMonitor> _logger;
    /// <summary>按中控主键分组的通讯缓存，支持并发读写。</summary>
    private readonly ConcurrentDictionary<Guid, TrafficBuffer> _buffers = new();
    /// <summary>待广播条目队列；单读者后台任务消费，推送与设备读写解耦。</summary>
    private readonly Channel<ControllerTrafficEntry> _pending =
        Channel.CreateBounded<ControllerTrafficEntry>(
            new BoundedChannelOptions(MaxPendingBroadcasts)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
    /// <summary>全局自增序号，用于前端排序和去重。</summary>
    private long _sequence;

    /// <summary>创建中控通讯监视器。</summary>
    /// <param name="hubContext">SignalR Hub 上下文。</param>
    /// <param name="logger">日志记录器。</param>
    public ControllerTrafficMonitor(
        IHubContext<ControlHub> hubContext,
        ILogger<ControllerTrafficMonitor> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    /// <summary>拼接中控对应的 SignalR 订阅组名。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <returns>组名。</returns>
    public static string GroupName(Guid controllerId) => $"{GroupPrefix}{controllerId}";

    /// <summary>记录一帧原始通讯；内存缓冲用于新打开面板时回填最近记录。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="frame">网关上报的原始通讯帧；空数据帧会被忽略。</param>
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
    /// <param name="controllerId">中控主键。</param>
    /// <param name="summary">事件摘要文本。</param>
    public void RecordEvent(Guid controllerId, string summary) =>
        RecordEntry(controllerId, EventDirection, summary, string.Empty);

    /// <summary>按时间顺序返回该中控最近保留的通讯记录。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <returns>最近记录快照；没有记录时为空数组。</returns>
    public IReadOnlyList<ControllerTrafficEntry> GetRecent(Guid controllerId) =>
        _buffers.TryGetValue(controllerId, out var buffer) ? buffer.Snapshot() : [];

    /// <summary>中控删除后丢弃缓存，避免诊断数据长期驻留。</summary>
    /// <param name="controllerId">中控主键。</param>
    public void Remove(Guid controllerId) => _buffers.TryRemove(controllerId, out _);

    /// <summary>写入内存缓存并投递到广播队列；投递失败（队列已满）时直接丢弃新条目，不阻塞调用方。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="direction">in/out/event。</param>
    /// <param name="summary">可读摘要。</param>
    /// <param name="hex">原始报文的十六进制文本。</param>
    private void RecordEntry(Guid controllerId, string direction, string summary, string hex)
    {
        // 全局序号使用原子递增，保证多连接并发上报时仍可全序比较。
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

    /// <summary>后台消费广播队列，把通讯记录实时推送给对应中控的订阅组；单条推送失败只记日志。</summary>
    /// <param name="stoppingToken">主机停止令牌。</param>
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

    /// <summary>把原始报文字节格式化为空格分隔的大写十六进制字符串。</summary>
    /// <param name="data">原始报文字节。</param>
    /// <returns>十六进制文本。</returns>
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

    /// <summary>按容量限制的先进先出通讯缓存，内部用锁保证多线程安全。</summary>
    private sealed class TrafficBuffer(int capacity)
    {
        /// <summary>按加入顺序保存的条目队列。</summary>
        private readonly Queue<ControllerTrafficEntry> _entries = new();
        /// <summary>保护队列读写的短临界区锁。</summary>
        private readonly Lock _lock = new();

        /// <summary>追加条目，超出容量时丢弃最旧条目。</summary>
        /// <param name="entry">待追加的通讯记录。</param>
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

        /// <summary>返回当前缓存的快照数组，供新打开的监视面板回填。</summary>
        /// <returns>按时间顺序排列的记录副本。</returns>
        public IReadOnlyList<ControllerTrafficEntry> Snapshot()
        {
            lock (_lock)
            {
                return _entries.ToArray();
            }
        }
    }
}
