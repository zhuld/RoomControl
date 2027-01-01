using System.Text.Json;
using System.Text.Json.Serialization;

namespace RoomControl.Api.Realtime;

/// <summary>实时 WebSocket 通道（<c>/ws/control</c>）的报文格式、心跳与限制常量，见 docs/realtime-protocol.md。</summary>
public static class RealtimeProtocol
{
    /// <summary>实时通道的 HTTP 路径。</summary>
    public const string Path = "/ws/control";

    /// <summary>服务端发送心跳 ping 的间隔（秒）。</summary>
    public const int PingIntervalSeconds = 15;

    /// <summary>服务端判定客户端失联的超时时间（秒）；超过该时间未收到客户端任何消息即关闭连接。</summary>
    public const int ClientTimeoutSeconds = 30;

    /// <summary>单条客户端消息允许的最大字节数，超出后以 1009 关闭连接。</summary>
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>单条 subscribe.rooms 消息允许携带的最大教室数量。</summary>
    public const int MaxRoomIdsPerBatch = 1_000;

    /// <summary>会话已失效（账号禁用、改密、过期或降权）时关闭连接的关闭码。</summary>
    public const int CloseSessionInvalid = 4401;

    /// <summary>心跳超时时关闭连接的关闭码。</summary>
    public const int CloseHeartbeatTimeout = 4408;

    // 事件载荷保留 null 字段（如 lastError: null），与既有接口行为一致。
    private static readonly JsonSerializerOptions EventJson = new(JsonSerializerDefaults.Web);

    // 控制类消息省略 null 字段，避免无 requestId 的 error 出现 "requestId": null。
    private static readonly JsonSerializerOptions ControlJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>序列化事件消息：<c>{"type":"event","event":"名称","payload":{...}}</c>。</summary>
    /// <param name="eventName">事件名。</param>
    /// <param name="payload">事件载荷。</param>
    /// <returns>UTF-8 编码的 JSON 字节。</returns>
    public static byte[] SerializeEvent(string eventName, object payload) =>
        JsonSerializer.SerializeToUtf8Bytes(new EventEnvelope("event", eventName, payload), EventJson);

    /// <summary>序列化请求确认消息。</summary>
    /// <param name="requestId">客户端请求标识，可为空。</param>
    /// <returns>UTF-8 编码的 JSON 字节。</returns>
    public static byte[] SerializeAck(string? requestId) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type = "ack", requestId }, ControlJson);

    /// <summary>序列化错误消息。</summary>
    /// <param name="requestId">对应请求标识，可为空。</param>
    /// <param name="code">错误码，如 bad_request、forbidden。</param>
    /// <param name="message">面向界面的中文错误说明。</param>
    /// <returns>UTF-8 编码的 JSON 字节。</returns>
    public static byte[] SerializeError(string? requestId, string code, string message) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type = "error", requestId, code, message }, ControlJson);

    /// <summary>序列化服务端心跳 ping。</summary>
    /// <returns>UTF-8 编码的 JSON 字节。</returns>
    public static byte[] SerializePing() => "{\"type\":\"ping\"}"u8.ToArray();

    /// <summary>序列化心跳应答 pong，并回显请求标识。</summary>
    /// <param name="requestId">对应 ping 的请求标识，可为空。</param>
    /// <returns>UTF-8 编码的 JSON 字节。</returns>
    public static byte[] SerializePong(string? requestId) =>
        requestId is null
            ? "{\"type\":\"pong\"}"u8.ToArray()
            : JsonSerializer.SerializeToUtf8Bytes(new { type = "pong", requestId }, ControlJson);

    /// <summary>事件消息信封；属性经驼峰策略序列化为 type、event、payload。</summary>
    private sealed record EventEnvelope(string Type, string Event, object Payload);
}
