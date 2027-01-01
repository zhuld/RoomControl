using System.Collections.Concurrent;
using System.Threading.Channels;

namespace RoomControl.Api.Realtime;

/// <summary>出站队列元素：普通文本消息，或请求发送关闭帧（CloseCode 非空）。</summary>
/// <param name="Payload">UTF-8 编码的 JSON 文本；关闭请求时为空。</param>
/// <param name="CloseCode">非空时表示发送关闭帧后结束连接。</param>
/// <param name="CloseReason">关闭原因。</param>
public readonly record struct RealtimeOutboundMessage(
    ReadOnlyMemory<byte> Payload,
    int? CloseCode = null,
    string? CloseReason = null);

/// <summary>一条实时 WebSocket 连接的身份信息、订阅集合与有界出站队列。</summary>
/// <remarks>出站队列只由连接的发送循环消费；队列满时由发布方主动断开慢连接，避免拖慢推送。</remarks>
public sealed class RealtimeConnection
{
    /// <summary>每条连接最多积压的出站消息数，超出后断开连接并由客户端重连后走快照校准。</summary>
    private const int OutboundCapacity = 512;

    private readonly Channel<RealtimeOutboundMessage> _outbound =
        Channel.CreateBounded<RealtimeOutboundMessage>(
            new BoundedChannelOptions(OutboundCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            });

    private readonly CancellationTokenSource _aborted = new();
    private readonly Action _abortTransport;
    private int _abortRequested;
    private long _lastReceivedAtUtcTicks;

    /// <summary>创建连接描述；此时尚未登记到 Hub 或连接登记表。</summary>
    /// <param name="connectionId">服务端生成的连接标识。</param>
    /// <param name="username">连接所属的规范化用户名。</param>
    /// <param name="securityStamp">建立连接时的账号安全戳，用于改密后判定连接过期。</param>
    /// <param name="sessionIssuedUnix">Cookie 中的会话签发时间（Unix 秒），可为空表示旧版 Cookie。</param>
    /// <param name="connectedAtUtc">连接建立时间（UTC）。</param>
    /// <param name="abortTransport">强制断开底层传输的回调。</param>
    public RealtimeConnection(
        string connectionId,
        string username,
        string? securityStamp,
        long? sessionIssuedUnix,
        DateTimeOffset connectedAtUtc,
        Action abortTransport)
    {
        ConnectionId = connectionId;
        Username = username;
        SecurityStamp = securityStamp;
        SessionIssuedUnix = sessionIssuedUnix;
        ConnectedAtUtc = connectedAtUtc;
        _abortTransport = abortTransport;
        _lastReceivedAtUtcTicks = connectedAtUtc.UtcTicks;
    }

    /// <summary>服务端生成的连接标识。</summary>
    public string ConnectionId { get; }

    /// <summary>连接所属的规范化用户名。</summary>
    public string Username { get; }

    /// <summary>建立连接时的账号安全戳。</summary>
    public string? SecurityStamp { get; }

    /// <summary>Cookie 中的会话签发时间（Unix 秒）。</summary>
    public long? SessionIssuedUnix { get; }

    /// <summary>连接建立时间（UTC），用于限制长连接最长存活时间。</summary>
    public DateTimeOffset ConnectedAtUtc { get; }

    /// <summary>已订阅的教室主键集合。</summary>
    public ConcurrentDictionary<Guid, byte> Rooms { get; } = new();

    /// <summary>已订阅的中控通讯主键集合（仅管理员）。</summary>
    public ConcurrentDictionary<Guid, byte> TrafficControllers { get; } = new();

    /// <summary>连接被强制中止时触发的取消令牌。</summary>
    public CancellationToken Aborted => _aborted.Token;

    /// <summary>出站消息读取端，仅由发送循环消费。</summary>
    public ChannelReader<RealtimeOutboundMessage> Outbound => _outbound.Reader;

    /// <summary>最近一次收到客户端消息的时间（UTC），用于判断心跳超时。</summary>
    public DateTimeOffset LastReceivedAtUtc =>
        new(Interlocked.Read(ref _lastReceivedAtUtcTicks), TimeSpan.Zero);

    /// <summary>记录收到客户端消息；任意客户端消息都视为连接存活的证据。</summary>
    public void Touch() =>
        Interlocked.Exchange(ref _lastReceivedAtUtcTicks, DateTimeOffset.UtcNow.UtcTicks);

    /// <summary>尝试把文本消息放入有界出站队列；队列已满或连接已结束时返回 false。</summary>
    /// <param name="payload">UTF-8 编码的 JSON 字节。</param>
    /// <returns>成功入队时返回 true。</returns>
    public bool TrySend(ReadOnlyMemory<byte> payload) =>
        _outbound.Writer.TryWrite(new RealtimeOutboundMessage(payload));

    /// <summary>请求发送关闭帧并结束连接；队列不可写时直接强制中止连接。</summary>
    /// <param name="closeCode">WebSocket 关闭码。</param>
    /// <param name="reason">关闭原因。</param>
    public void RequestClose(int closeCode, string reason)
    {
        if (!_outbound.Writer.TryWrite(new RealtimeOutboundMessage(default, closeCode, reason)))
        {
            Abort();
        }
    }

    /// <summary>结束出站队列，通知发送循环不再有新消息。</summary>
    public void CompleteOutbound() => _outbound.Writer.TryComplete();

    /// <summary>强制中止连接：取消连接令牌、结束出站队列并断开底层传输；可重复调用。</summary>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _abortRequested, 1) != 0)
        {
            return;
        }

        _aborted.Cancel();
        _outbound.Writer.TryComplete();
        try
        {
            _abortTransport();
        }
        catch (Exception)
        {
            // 底层传输可能已同时关闭，忽略中止异常。
        }
    }
}
