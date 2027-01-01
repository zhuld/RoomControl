# 实时通道协议（纯 WebSocket）

RoomControl 的实时状态推送走一条独立的纯 WebSocket 文本通道，不依赖 SignalR。本文档是跨语言实现契约：客户端、服务端或将来替换后端的实时层都按此实现。

服务端实现位于 [ControlWebSocketHandler.cs](../backend/RoomControl.Api/Realtime/ControlWebSocketHandler.cs)、[RealtimeHub.cs](../backend/RoomControl.Api/Realtime/RealtimeHub.cs)，前端客户端位于 [controlSocket.ts](../web/src/lib/controlSocket.ts)。

## 端点与握手

- 地址：`GET /ws/control`，HTTP/1.1 Upgrade 到 WebSocket。
- 认证：与 REST 共用 Cookie `RoomControl.Auth`。浏览器同源连接会自动携带 Cookie；非浏览器客户端需在握手请求头携带 `Cookie`。
- 未登录或登录失效时握手返回 `401`，不升级。
- Origin 校验：与 `/api` 相同，跨源 `Origin` 返回 `403`（`Security:AllowedOrigins` 白名单除外）。
- 限流：握手请求与 `/api` 共用按 IP 的每分钟配额（`RateLimiting:ApiPermitLimit`，默认 300），超出返回 `429`。
- 连接数：单个账号最多同时保持 32 条实时连接，超出时握手返回 `429`。
- 协议：每条消息是一个 UTF-8 JSON 文本帧；二进制帧以 `1003` 关闭；单条客户端消息上限 64 KB，超出以 `1009` 关闭。
- 入站消息配额：每条连接每 10 秒最多处理 60 条客户端消息（`ping`/`pong` 与订阅请求都计入），超出以 `1008` 关闭连接。
- 连接建立后、以及每次订阅操作前，服务端都会按数据库当前会话复核账号（启用、安全戳一致、未超过绝对会话寿命与连接最长存活时间），失效时以 `4401` 关闭连接。账号被禁用、删除、降权或改密时服务端也会立即断开对应连接。

## 消息信封

客户端到服务端：

```json
{ "type": "subscribe.room", "requestId": "req-1", "roomId": "3f2504e0-4f89-11d3-9a0c-0305e82c3301" }
```

服务端到客户端（事件）：

```json
{ "type": "event", "event": "joinStateChanged", "payload": { "controllerId": "…", "joinNumber": 6, "value": true } }
```

所有客户端请求都可携带字符串 `requestId`；服务端处理成功后回 `ack`，失败回 `error`（带同一 `requestId`）。不携带 `requestId` 时服务端不发送确认。

## 客户端消息

| `type` | 字段 | 权限 | 说明 |
| --- | --- | --- | --- |
| `subscribe.room` | `roomId: guid` | 任意有效会话 | 订阅教室状态事件；教室不存在返回 `not_found` |
| `subscribe.rooms` | `roomIds: guid[]` | 任意有效会话 | 批量订阅教室（单条最多 1000 个），仅订阅存在的教室、忽略不存在的 ID；用于连接建立时一次订阅全部教室 |
| `unsubscribe.room` | `roomId: guid` | 任意有效会话 | 取消订阅教室 |
| `subscribe.traffic` | `controllerId: guid` | 仅 `admin` | 订阅中控原始通讯；非管理员收到 `forbidden` 错误且连接保持；中控不存在返回 `not_found` |
| `unsubscribe.traffic` | `controllerId: guid` | 任意有效会话 | 取消订阅中控通讯 |
| `ping` | 无 | 任意 | 心跳探测；服务端回 `pong` 并回显 `requestId` |
| `pong` | 无 | 任意 | 对服务端 `ping` 的应答 |

示例：

```json
{ "type": "ping", "requestId": "req-2" }
{ "type": "pong" }
{ "type": "subscribe.traffic", "requestId": "req-3", "controllerId": "…" }
```

未知类型、字段缺失或 GUID 非法时返回 `bad_request` 错误，连接保持。

## 服务端消息

| `type` | 字段 | 说明 |
| --- | --- | --- |
| `event` | `event: string`、`payload: object` | 状态推送，事件名与载荷见 [api.md](./api.md) 第 17 节 |
| `ack` | `requestId?: string` | 请求处理成功 |
| `error` | `requestId?: string`、`code: string`、`message: string` | 请求失败；`code` 为 `bad_request`、`forbidden` 或 `not_found` |
| `ping` | 无 | 服务端心跳，每 15 秒一次 |
| `pong` | `requestId?: string` | 对客户端 `ping` 的应答 |

事件名固定为 `joinStateChanged`、`joinValueChanged`、`controllerStatusChanged`、`controllerTraffic`；载荷字段与原 SignalR 推送完全一致，属性名 camelCase，载荷中的 `null` 字段保留（如 `lastError: null`）。

## 心跳与超时

- 服务端每 15 秒发送一次 `{"type":"ping"}`；客户端收到后应回复 `{"type":"pong"}`。
- 服务端超过 30 秒未收到客户端任何消息（含 `pong` 与任意请求）即以 `4408` 关闭连接。
- 客户端超过 30 秒未收到服务端任何消息（含 `ping` 与 `event`）即视为失联，主动关闭并按指数退避重连。
- 浏览器 WebSocket API 不暴露协议层 ping/pong 帧，因此心跳在应用层用 JSON 消息实现；服务端同时启用了 WebSocket 协议层 KeepAlive（30 秒）供代理保活。

## 关闭码

| 关闭码 | 含义 |
| --- | --- |
| `1000` | 正常关闭（客户端主动关闭或对端关闭应答） |
| `1003` | 收到二进制帧 |
| `1008` | 策略违规（入站消息超过每 10 秒 60 条的配额） |
| `1009` | 消息超过 64 KB |
| `4401` | 会话失效（账号禁用/删除、改密、角色降级到不满足管理员订阅、会话过期） |
| `4408` | 心跳超时 |

## 投递语义与一致性

- 只推变化，不补发：断线、重连期间的事件不会重放；状态先落库再推送，推送失败只记服务端日志。
- 每条连接出站队列有界（512 条）；队列满时服务端断开该慢连接，客户端重连后通过 REST 快照校准。
- 客户端收到事件后按 `epoch` 与 `version` 检测：同一 `epoch` 内 `version` 跳号时调用 `GET /api/rooms/{roomId}/state` 补齐单个教室；`epoch` 变化说明服务端重启，调用 `GET /api/rooms` 整体校准。
- 重连成功后必须重新发送所有 `subscribe.room`，正在监视通讯时重新发送 `subscribe.traffic` 并清空旧序号、回填 `GET /api/controllers/{controllerId}/traffic` 缓存（通讯记录用 `sequence` 去重）。
- 命令控制不依赖推送：`POST /api/joins/{mappingId}/pulse` 返回 `202` 后，以设备后续上报的 Join 值为准。

## 客户端实现要求

要获得与 Web 前端一致的行为，新客户端需要：

1. 断线后指数退避重连（1 秒起、5 秒封顶），重连成功后重新订阅并校准快照；收到关闭码 `4401` 时停止自动重连，等待重新登录后再新建连接；
2. 30 秒未收到服务端消息判定失联；收到 `ping` 时回复 `pong`；
3. 订阅请求带 `requestId` 并等待 `ack`/`error`，超时（建议 10 秒）视为失败；
4. 不把“请求已发出”当作“订阅已生效”，以 `ack` 为准；
5. 只订阅真实存在的教室与中控；大量教室使用 `subscribe.rooms` 批量订阅，并控制入站消息频率在配额以内。
