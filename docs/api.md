# RoomControl API 参考

本文档描述 RoomControl 后端对外提供的 HTTP API 与实时通道。端点实现位于 [Program.cs](../backend/RoomControl.Api/Program.cs)（Minimal API）、[ControlWebSocketHandler.cs](../backend/RoomControl.Api/Realtime/ControlWebSocketHandler.cs)（实时推送，协议见 [realtime-protocol.md](./realtime-protocol.md)），请求模型位于 [ApiContracts.cs](../backend/RoomControl.Api/Contracts/ApiContracts.cs)。

## 目录

- [1. 基础约定](#1-基础约定)
- [2. 认证、角色与权限](#2-认证角色与权限)
- [3. 错误、限流与审计](#3-错误限流与审计)
- [4. 端点总览](#4-端点总览)
- [5. 运行状态与站点品牌](#5-运行状态与站点品牌)
- [6. 认证与会话](#6-认证与会话)
- [7. 用户管理](#7-用户管理)
- [8. 楼栋与楼层](#8-楼栋与楼层)
- [9. 教室](#9-教室)
- [10. 中控连接](#10-中控连接)
- [11. 控制点](#11-控制点)
- [12. 控制指令](#12-控制指令)
- [13. 定时任务](#13-定时任务)
- [14. 手动任务](#14-手动任务)
- [15. 操作日志](#15-操作日志)
- [16. 配置导入导出](#16-配置导入导出)
- [17. 实时推送（WebSocket）](#17-实时推送websocket)
- [18. 数据模型](#18-数据模型)
- [19. 业务规则与生命周期](#19-业务规则与生命周期)

## 1. 基础约定

| 项目 | 说明 |
| --- | --- |
| 传输 | HTTP/1.1，默认同源部署；生产环境应由反向代理终止 TLS |
| 前缀 | 业务接口统一为 `/api/*`；健康检查为 `/health`（兼容）与 `/health/live`、`/health/ready`；实时通道为 `/ws/control` |
| 请求格式 | `Content-Type: application/json`，UTF-8 |
| 响应格式 | JSON，属性名使用 **camelCase**，枚举序列化为字符串（如 `"Once"`、`"Weekly"`） |
| 标识 | 所有资源 ID 为 GUID 字符串 |
| 时间 | 带 `*Utc` 后缀的字段为 UTC 时间点，ISO 8601 格式（如 `2026-01-01T08:00:00+00:00`）；`runAtLocal` 为站点时区墙上时间，`localTime` 为 `HH:mm:ss` |
| 空响应 | 更新、删除成功返回 `204 No Content`，无响应体 |
| 静态资源 | 非 `/api`、`/health`、`/ws` 的 GET 请求回落到 `wwwroot/index.html`（单页应用路由） |

**时间语义**：平台按单一站点部署，定时任务使用 **`Site:TimeZoneId`** 指定的站点时区解释和执行（未配置时沿用服务器本地时区）；接口中的 `*Utc` 字段只用于跨端传输与展示。修改站点时区会改变已有每周任务的触发时刻。

**并发与实时性**：控制点状态以中控上报为准。REST 快照接口返回数据库中的最新快照，实时通道推送增量变化；两者配合使用，不能把“指令已写入 TCP”视为设备状态已变更。

## 2. 认证、角色与权限

### 2.1 会话

- 登录成功后服务端下发 Cookie `RoomControl.Auth`：`HttpOnly`、`SameSite=Strict`、滑动过期 8 小时，并受默认 24 小时的绝对会话寿命限制（`Authentication:AbsoluteSessionLifetimeHours`，1–168 小时）；HTTPS 请求下附带 `Secure`。生产环境默认拒绝非 HTTPS 请求（回环访问除外）；非回环 HTTP 仅可通过显式配置 `Authentication:AllowInsecureHttp=true` 启用，此时密码和会话 Cookie 可能被网络窃听。设置 `Authentication:RequireHttps=true` 可强制 Cookie 始终附带 `Secure`。
- 除标注 **匿名** 的端点外，所有 `/api` 端点与 `/ws/control` 都要求有效会话。
- 每次请求都会重新校验账号是否仍然存在且启用：账号被禁用或删除后会话立即失效（返回 `401`），角色被调整后新权限立即生效。
- 密码修改或管理员重置密码会轮换账号安全戳，此前签发的 Cookie 立即失效（返回 `401`），需要重新登录。
- 未认证返回 `401`，已认证但角色不足返回 `403`，两者均为*空响应体*（Cookie 认证不重定向到登录页）。

### 2.2 角色

| 角色标识 | 显示名 | 权限范围 |
| --- | --- | --- |
| `admin` | 管理员 | 全部配置、用户管理、操作日志、控制指令、定时任务 |
| `operator` | 操作员 | 查看状态、查看操作日志、发送控制指令、创建/修改/暂停/恢复/触发/删除定时任务 |
| `viewer` | 观看员 | 只读：查看教室、控制点状态与中控在线情况（无操作日志） |

### 2.3 权限策略

接口使用两种策略：

- `AdminOnly`：仅 `admin`。
- `OperatorOrAdmin`：`admin` 或 `operator`。
- 未标注策略的业务端点：任意已登录角色（含 `viewer`）。

## 3. 错误、限流与审计

### 3.1 错误响应

未捕获的异常由全局异常处理器转为 [RFC 7807 ProblemDetails](https://www.rfc-editor.org/rfc/rfc7807)：

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "Invalid request",
  "status": 400,
  "detail": "教室名称必填且不能超过 120 个字符。"
}
```

| 异常类型 | HTTP 状态 | `title` |
| --- | --- | --- |
| `KeyNotFoundException` | `404` | `Not found` |
| `ArgumentException` | `400` | `Invalid request` |
| `ConflictException` | `409` | `Operation cannot be completed` |
| `DbUpdateException`（唯一约束冲突） | `409` | `Operation cannot be completed`，`detail` 固定为「数据与现有记录冲突，请刷新后重试。」 |
| `ControllerUnavailableException` / `CameraUnavailableException` | `503` | `Controller unavailable` / `Camera unavailable` |
| 其他异常（含 `InvalidOperationException`） | `500` | `Unexpected server error`（`detail` 不返回，错误写入服务端日志） |

少数端点返回自定义的 `400` 响应体 `{ "detail": "…" }`（修改密码时原密码错误、日志保留天数越界），其余端点统一使用 ProblemDetails。

所有响应附带 `X-Content-Type-Options: nosniff`、`X-Frame-Options: DENY` 与 `Referrer-Policy: no-referrer`。未知的 `/api` 路径返回 `404`；其余未匹配路径回退到单页应用入口。

### 3.2 限流

| 端点 | 维度 | 限制 | 超出时 |
| --- | --- | --- | --- |
| `POST /api/auth/login` | 来源 IP | 每分钟 20 次（`RateLimiting:LoginPermitLimit`） | `429` |
| 录像片段下载与预览 | 来源 IP | 独立令牌桶：容量 300、每秒补充 150，最多排队 16 个请求 | `429` |
| 其余 `/api/*` | 来源 IP | 每分钟 300 次（`RateLimiting:ApiPermitLimit`） | `429` |

登录和通用 API 的默认值可通过配置覆盖；录像片段使用独立额度，避免播放器读取大量 Range 时影响其他接口。集成测试会放宽登录限制以避免共享 IP 的用例互相影响。

另有账号级登录保护：同一账号在 15 分钟内连续失败 5 次后锁定 5 分钟；锁定期间与凭据错误一样返回 `401`，不暴露账号状态。登录成功即清除失败计数。失败记录持久化在 `LoginAttempts` 表，服务重启后锁定仍然有效。

来源 IP 通过 `X-Forwarded-For` 等可信代理头解析（默认仅信任本机代理）。远程代理必须通过 `ForwardedHeaders:KnownProxies` 显式配置，例如 `ForwardedHeaders__KnownProxies__0=10.0.0.10`；部署脚本也支持 `-KnownProxies`。

### 3.3 审计

中间件记录所有 `/api` 下的 `POST`/`PUT`/`PATCH`/`DELETE` 请求（仅审计配置导出、备份列表与录像下载等敏感读取 `GET`，且不含界面偏好设置）：

- 不保存请求正文、密码或 Cookie，只记录分类、可读操作名、操作对象、操作者、HTTP 状态码与 UTC 时间。
- 操作对象在请求执行前解析，因此删除操作仍能记录被删除对象及其所属教室。
- 创建类请求优先使用响应 `Location` 头解析新对象。
- 设备上报引起的电平变化与中控上下线由后台写入，操作者分别为「设备」和「系统」。
- 定时任务（定时任务）与手动任务的创建、修改、删除等改动统一写入 `schedule` 分类（操作记录页显示为「任务」）；手动任务的执行仍按人工下发记入 `control` 分类。
- 定时任务由 Quartz 后台触发，不经过上述中间件；每次下发指令都会写入一条 `schedule` 分类记录（动作如「自动执行定时任务 Join 7」，对象包含教室、控制点与任务名称，操作者为「系统」），逐教室结果仍保留在执行记录中。停机期间错过的一次性任务按组记录一条。
- API 手动触发定时任务时，请求本身记入 `schedule` 分类；实际下发复用 Quartz 执行逻辑，逐个目标记录命令结果与执行记录。
- 摄像头 PTZ 操作单独记入 `camera` 分类；连续移动和停止会记录具体方向与动作，预置位保存/调用会记录预置位编号；摄像头预览会话的建立与关闭分别记为「打开摄像头预览」「关闭摄像头预览」。
- 操作名称按路由模板映射为中文文案；查询时未登记或无法匹配的历史动作显示为「未知操作」，通配回退路由显示为「访问未知接口」，不在操作记录中显示 API 方法与路径。
- 审计写入失败只记录服务端告警，不影响原请求结果。
- 系统每天凌晨 3 点（站点时区）按「日志保留天数」清理过期记录，启动时也会清理一次；默认保留 60 天，设为 `0` 表示永久保留。

## 4. 端点总览

| 方法 | 路径 | 权限 | 说明 |
| --- | --- | --- | --- |
| GET | `/health` | 匿名 | 数据库连通性检查（等同 `/health/ready`，保留兼容） |
| GET | `/health/live` | 匿名 | 进程存活探针，不访问数据库 |
| GET | `/health/ready` | 匿名 | 数据库就绪探针 |
| GET | `/health/mediamtx` | 匿名 | MediaMTX 控制接口探针，可用返回 `200`，不可用返回 `503` |
| GET | `/api/version` | 匿名 | 后端版本号 |
| GET | `/api/mediamtx/version` | 已登录 | 当前 MediaMTX 实例的版本号 |
| GET | `/api/branding` | 匿名 | 读取站点名称、副标题与 Logo |
| PUT | `/api/branding` | admin | 保存站点品牌 |
| POST | `/api/auth/login` | 匿名（限流 20/分钟/IP） | 登录并建立会话 |
| POST | `/api/auth/logout` | 已登录 | 退出登录 |
| GET | `/api/auth/me` | 已登录 | 当前账号与角色 |
| GET | `/api/auth/ui-preferences` | 已登录 | 读取当前账号的界面偏好 |
| PUT | `/api/auth/ui-preferences` | 已登录 | 保存当前账号的界面偏好 |
| POST | `/api/auth/change-password` | 已登录 | 修改自己的密码 |
| GET | `/api/users` | admin | 账号列表 |
| POST | `/api/users` | admin | 创建账号 |
| PUT | `/api/users/{id}` | admin | 更新账号角色、启用状态或密码 |
| DELETE | `/api/users/{id}` | admin | 删除账号 |
| GET | `/api/buildings` | 已登录 | 楼栋与楼层树 |
| POST | `/api/buildings` | admin | 创建楼栋 |
| PUT | `/api/buildings/{buildingId}` | admin | 重命名楼栋 |
| DELETE | `/api/buildings/{buildingId}` | admin | 删除楼栋 |
| POST | `/api/buildings/{buildingId}/floors` | admin | 在楼栋下创建楼层 |
| PUT | `/api/floors/{floorId}` | admin | 重命名楼层 |
| DELETE | `/api/floors/{floorId}` | admin | 删除楼层 |
| GET | `/api/controller-types` | 已登录 | 支持的中控类型 |
| GET | `/api/rooms` | 已登录 | 教室、中控与控制点状态快照（含 `stateEpoch`/`stateVersion`） |
| GET | `/api/rooms/{roomId}/state` | 已登录 | 单房间状态快照；用于实时事件跳号或重连后补齐 |
| GET | `/api/camera/recordings` | admin / operator | 按楼栋、楼层、教室及开始时间筛选录像；不传筛选条件时返回全部录像 |
| GET | `/api/camera/recording-rooms` | 已登录 | 返回当前正在录像的教室 ID 数组 |
| POST | `/api/rooms` | admin | 创建教室 |
| PUT | `/api/rooms/{roomId}` | admin | 更新教室名称与位置 |
| DELETE | `/api/rooms/{roomId}` | admin | 删除教室及其中控 |
| PUT | `/api/rooms/{roomId}/camera` | admin | 兼容旧版：配置或清除教室首个网络摄像头 |
| POST | `/api/rooms/{roomId}/cameras` | admin | 为教室添加一路网络摄像头 |
| PUT | `/api/rooms/{roomId}/cameras/{cameraId}` | admin | 更新指定网络摄像头 |
| DELETE | `/api/rooms/{roomId}/cameras/{cameraId}` | admin | 删除指定网络摄像头 |
| GET | `/api/rooms/{roomId}/cameras/{cameraId}/ptz-capability` | operator / admin | 检测指定摄像头 PTZ 能力 |
| POST | `/api/rooms/{roomId}/cameras/{cameraId}/ptz` | operator / admin | 移动或停止指定摄像头 |
| PUT | `/api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}` | operator / admin | 保存指定摄像头预置位 |
| POST | `/api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}/recall` | operator / admin | 调用指定摄像头预置位 |
| POST | `/api/rooms/{roomId}/cameras/{cameraId}/recordings/start` | operator / admin | 从指定摄像头开始手动录像 |
| POST | `/api/rooms/{roomId}/cameras/{cameraId}/whep` | operator / admin | 建立指定摄像头 WebRTC 播放会话 |
| DELETE | `/api/rooms/{roomId}/cameras/{cameraId}/whep/{sessionId}` | operator / admin | 关闭指定摄像头 WebRTC 播放会话 |
| GET | `/api/rooms/{roomId}/camera/ptz-capability` | operator / admin | 自动检查 ONVIF 或海康 ISAPI PTZ 能力 |
| POST | `/api/rooms/{roomId}/camera/ptz` | operator / admin | 通过 ONVIF 或海康 ISAPI 移动或停止摄像头 |
| PUT | `/api/rooms/{roomId}/camera/ptz/presets/{presetId}` | operator / admin | 保存摄像头预置位 1–6 |
| POST | `/api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall` | operator / admin | 调用摄像头预置位 1–6 |
| POST | `/api/rooms/{roomId}/camera/whep` | operator / admin | 同源 WHEP 代理：建立摄像头 WebRTC 播放会话 |
| DELETE | `/api/rooms/{roomId}/camera/whep/{sessionId}` | operator / admin | 关闭本人（或管理员关闭任意）WHEP 会话 |
| POST | `/api/rooms/{roomId}/controller` | admin | 为教室接入中控 |
| PUT | `/api/controllers/{controllerId}` | admin | 更新中控连接配置 |
| DELETE | `/api/controllers/{controllerId}` | admin | 删除中控 |
| GET | `/api/controllers/{controllerId}/traffic` | admin | 最近中控原始通讯报文（诊断） |
| DELETE | `/api/controllers/{controllerId}/traffic` | admin | 清空该中控的通讯数据缓存（清除内存中的历史报文） |
| GET | `/api/controllers/{controllerId}/joins` | admin | 列出该中控所有类型的 Join 映射及状态 |
| POST | `/api/controllers/{controllerId}/joins` | admin | 创建数字、模拟或串口控制点 |
| PUT | `/api/controllers/{controllerId}/joins/order` | admin | 保存控制点顺序 |
| POST | `/api/controllers/{controllerId}/joins/copy-all` | admin | 复制全部控制点到其他教室 |
| PUT | `/api/joins/{mappingId}` | admin | 更新控制点 |
| GET | `/api/joins/{mappingId}/state` | 已登录 | 读取数字、模拟或串口状态 |
| DELETE | `/api/joins/{mappingId}` | admin | 删除控制点 |
| POST | `/api/joins/{mappingId}/copy` | admin | 复制单个控制点到其他教室 |
| POST | `/api/joins/{mappingId}/pulse` | operator / admin | 发送一次脉冲 |
| POST | `/api/joins/{mappingId}/analog` | operator / admin | 设置模拟 Join 数值 |
| POST | `/api/joins/{mappingId}/serial` | operator / admin | 设置串口 Join 文本 |
| GET | `/api/schedules` | 已登录 | 全部定时任务目标 |
| POST | `/api/schedules` | operator / admin | 创建定时任务组 |
| PUT | `/api/schedules/groups/{groupId}` | operator / admin | 修改整组任务 |
| DELETE | `/api/schedules/groups/{groupId}` | operator / admin | 删除整组任务 |
| POST | `/api/schedules/groups/{groupId}/pause` | operator / admin | 暂停整组任务 |
| POST | `/api/schedules/groups/{groupId}/resume` | operator / admin | 恢复整组任务 |
| POST | `/api/schedules/groups/{groupId}/run` | operator / admin | 立即触发整组定时任务一次 |
| DELETE | `/api/schedules/{scheduleId}` | operator / admin | 删除单个任务目标 |
| GET | `/api/schedules/{scheduleId}/executions` | 已登录 | 单个任务目标的执行记录 |
| GET | `/api/manual-tasks` | 已登录 | 全部手动任务及目标 |
| POST | `/api/manual-tasks` | operator / admin | 创建手动任务 |
| PUT | `/api/manual-tasks/{taskId}` | operator / admin | 修改手动任务 |
| PUT | `/api/manual-tasks/order` | operator / admin | 调整手动任务顺序 |
| DELETE | `/api/manual-tasks/{taskId}` | operator / admin | 删除手动任务 |
| POST | `/api/manual-tasks/{taskId}/run` | operator / admin | 立即向全部目标教室下发 |
| GET | `/api/manual-tasks/{taskId}/executions` | 已登录 | 手动任务执行记录 |
| GET | `/api/logs` | operator / admin | 分页查询操作日志（`limit`/`offset`/`category`/`q`） |
| GET | `/api/logs/counts` | operator / admin | 筛选区间内的日志分类计数 |
| GET | `/api/logs/days` | operator / admin | 有记录的日期汇总（日期选择器标记） |
| GET | `/api/logs/settings` | admin | 读取日志保留天数 |
| PUT | `/api/logs/settings` | admin | 更新日志保留天数并立即清理 |
| GET | `/api/config/export` | admin | 导出全部业务配置（不含账号与日志；摄像头密码默认脱敏） |
| POST | `/api/config/import` | admin | 导入配置文件并整体替换现有配置 |
| GET | `/api/openapi/v1.json` | admin | 从端点元数据生成的 OpenAPI 契约 |
| GET | `/api/diagnostics` | admin | 运行诊断：在线中控、脉冲计数、迁移与磁盘 |
| GET | `/api/system/status` | admin | 各服务模块的运行状态与版本号 |
| POST | `/api/system/modules/{moduleId}/control` | admin | 停止、启动或重启服务模块 |
| POST | `/api/backups` | admin | 立即生成数据库一致性备份 |
| GET | `/api/backups` | admin | 列出已有数据库备份 |
| WebSocket | `/ws/control` | 已登录 | 纯 WebSocket 实时状态推送（协议见 [realtime-protocol.md](./realtime-protocol.md)） |

## 5. 运行状态与站点品牌

### `GET /health`、`GET /health/live`、`GET /health/ready`

匿名。`/health/live` 只表示进程存活，返回 `{ "status": "ok" }`；`/health/ready` 与兼容保留的 `/health` 检查数据库连通性，不返回版本或敏感信息。

```json
{ "status": "ok", "database": "ok" }
```

数据库不可用或数据库所在磁盘剩余空间低于 `Diagnostics:MinimumFreeDiskMegabytes`（默认 512 MB）时，`/health/ready` 与 `/health` 返回 `503` ProblemDetails。

`/health/mediamtx` 检查配置的 MediaMTX 控制 API 是否可达，成功返回 `{ "status": "ok" }`，失败返回 `503` ProblemDetails；该检查不改变 `/health` 和 `/health/ready` 的语义。

### `GET /api/diagnostics`

仅 `admin`。返回进程与运行期计数，便于现场排查：

```json
{
  "uptimeSeconds": 3600,
  "controllers": { "online": 2, "total": 3 },
  "pulses": { "success": 120, "failure": 1 },
  "joinUpdates": 8842,
  "connectionChanges": 6,
  "cameras": { "activeSessions": 1, "rejectedRequests": 0 },
  "database": {
    "sizeBytes": 245760,
    "freeDiskBytes": 53687091200
  },
  "logDirectory": "C:\\ProgramData\\RoomControl\\logs"
}
```

同时通过 `System.Diagnostics.Metrics` 暴露 `roomcontrol.pulses`、`roomcontrol.join_updates`、`roomcontrol.connection_changes` 三个指标，便于外部采集器订阅。

### `GET /api/system/status`

仅 `admin`。设置页「服务状态」子页面展示各服务模块的状态、版本号与关键运行信息；响应不缓存。独立媒体服务或独立 CIP 网关不可达时仍返回 `200`，对应模块标记为 `unavailable`，不会导致整个接口失败。Web 前端版本由页面构建期注入（与后端同一自动版本号），不在此接口返回。

```json
{
  "api": {
    "version": "1.7.0",
    "uptimeSeconds": 3600,
    "logDirectory": "C:\\ProgramData\\RoomControl\\logs"
  },
  "database": {
    "status": "ok",
    "sizeBytes": 245760,
    "freeDiskBytes": 53687091200
  },
  "mediaDatabase": {
    "status": "ok",
    "sizeBytes": 1048576,
    "freeDiskBytes": 53687091200
  },
  "media": {
    "mode": "InProcess",
    "status": "ok",
    "version": "1.7.0",
    "uptimeSeconds": 3600,
    "detail": null
  },
  "controllerGateway": {
    "mode": "Remote",
    "status": "ok",
    "version": "1.0.0",
    "uptimeSeconds": 120,
    "detail": null
  },
  "mediaMtx": {
    "status": "available",
    "version": "v1.23.0",
    "managed": true
  },
  "controllers": {
    "online": 2,
    "total": 3
  }
}
```

`media` 与 `controllerGateway` 的 `mode` 为 `InProcess` 或 `Remote`（两者默认均为 `Remote`）；后端各项目共用同一自动生成的构建版本（见 [backend/Directory.Build.props](../backend/Directory.Build.props)），进程内模式直接使用 API 程序集版本，独立进程模式通过内部状态端点获取版本与运行时长。`database` 为核心数据库、`mediaDatabase` 为媒体数据库，均返回连通状态（`ok` 或 `unavailable`）、文件大小与所在磁盘剩余空间；进程内模式读取本机配置的媒体库文件，独立媒体服务模式取自媒体服务 `/internal/media/v1/status` 的返回值。`mediaMtx.status` 为 `available` 或 `unavailable`，`managed` 表示是否由 RoomControl 启动并托管该 MediaMTX 进程（对应 `Camera:MediaMtx:Enabled`）。

### `POST /api/system/modules/{moduleId}/control`

仅 `admin`。对服务模块执行 `start`、`stop` 或 `restart`，请求体为 `{ "action": "restart" }`。设置页仅提供启动操作；接口仍支持停止和重启。支持的模块：

| moduleId | 控制方式 | 说明 |
|---|---|---|
| `api` | 托盘命名管道（托盘部署）或 Windows 服务（服务部署） | 仅支持 `stop`、`restart`；`start` 返回 `409`。通过托盘时只重启 API 进程，媒体服务与 CIP 网关保持运行 |
| `media` | 托盘命名管道或 Windows 服务 | 仅独立进程模式可控制；`InProcess` 时返回 `409` |
| `controller-gateway` | 托盘命名管道或 Windows 服务 | 仅独立进程模式可控制；`InProcess` 时返回 `409` |
| `mediamtx` | API 托管的子进程 | 仅 `Camera:MediaMtx:Enabled=true` 时可控制；外部实例返回 `409` |

操作完成返回 `200` 和 `{ "module": "media", "action": "restart", "message": "媒体服务已重启。", "pending": false }`；`api` 的停止或重启已受理但进程即将中断，返回 `202` 且 `pending` 为 `true`。当前状态冲突（未运行、已在运行、进程内模式）返回 `409`；托盘或 Windows 服务控制失败返回 `503`。服务部署时 Service 账户需要对 `RoomControl`、`RoomControl.Media`、`RoomControl.Gateway` 三个服务的查询与启停权限，安装脚本会自动授予；服务名可通过 `ModuleControl:ApiServiceName`、`ModuleControl:MediaServiceName`、`ModuleControl:GatewayServiceName` 覆盖。

### `POST /api/backups`、`GET /api/backups`

仅 `admin`。`POST` 立即为核心数据库和已初始化的独立媒体数据库分别使用 SQLite `VACUUM INTO` 生成一致性快照，并返回核心库快照 `{ fileName, sizeBytes, createdAtUtc }`；`GET` 按时间倒序列出两类数据库快照，媒体库文件名以 `roomcontrol-media-` 开头。默认写入 `<数据目录>\backups`（可通过 `Backup:Directory` 覆盖），每类保留 `Backup:RetentionCount`（默认 14）份。录像视频文件与 Data Protection 密钥不包含在数据库快照内。调度器每天凌晨 2 点（站点时区）自动执行一次。

### `GET /api/version`

匿名。返回后端版本号，由 [backend/Directory.Build.props](../backend/Directory.Build.props) 按 Git 提交数自动生成（形如 `1.7.253`，前两段由 `VersionPrefix` 手动维护；没有 Git 信息时回退为 `1.7.0`）。设置页「服务状态」通过 `GET /api/system/status` 统一展示 Web、API 与各服务模块版本；该端点保留给安装脚本与外部检查使用。

```json
{ "version": "1.2.0" }
```

### `GET /api/mediamtx/version`

任意登录用户。返回当前 MediaMTX 控制接口报告的版本，例如 `{ "version": "v1.23.0" }`；成功响应不缓存。服务不可达或版本响应无效时返回 `503`。

### `GET /api/branding`

匿名。登录页在认证前读取品牌信息。

```json
{
  "displayName": "RoomControl",
  "subtitle": "教室中控平台",
  "logoDataUrl": null,
  "timeZoneId": "Asia/Shanghai"
}
```

`timeZoneId` 是实际生效的站点时区（`Site:TimeZoneId`，未配置时为服务器本地时区），仅用于界面提示任务时间的解释方式。

### `PUT /api/branding`

仅 `admin`。保存站点名称、副标题与 Logo。

请求：

```json
{
  "displayName": "一号教学楼中控",
  "subtitle": "教室集中控制平台",
  "logoDataUrl": "data:image/png;base64,iVBORw0KGgo..."
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `displayName` | string | 必填，≤ 60 字符 |
| `subtitle` | string | ≤ 80 字符，可为空 |
| `logoDataUrl` | string \| null | 必须为 `data:image/` 开头的 Data URL，≤ 300,000 字符（约 200 KB 图片），传 `null` 清除 |

响应：`200`，返回保存后的 `{ displayName, subtitle, logoDataUrl }`。

## 6. 认证与会话

### `POST /api/auth/login`

匿名，按 IP 限流（20 次/分钟）。

请求：

```json
{ "username": "admin", "password": "••••••••" }
```

响应：

| 状态 | 说明 |
| --- | --- |
| `204` | 登录成功，响应附带会话 Cookie |
| `401` | 用户名/密码错误，或账号锁定/已禁用（不区分原因，无响应体） |
| `429` | 超过 IP 限流 |

### `POST /api/auth/logout`

需要登录。注销当前会话，返回 `204`。

### `GET /api/auth/me`

需要登录。返回当前会话身份：

```json
{ "username": "admin", "role": "admin" }
```

### `GET /api/auth/ui-preferences` / `PUT /api/auth/ui-preferences`

界面偏好与当前登录账号关联，在不同电脑或浏览器登录时保持一致。读取时未设置过的账号返回 `{"preferences": null}`；更新请求必须是 8 KiB 以内的 JSON 对象，成功返回 `204`。前端会在首次登录时把旧浏览器本地保存的偏好迁移到该账号。

```json
{
  "preferences": {
    "theme": "pine",
    "density": "comfortable",
    "motion": "auto",
    "railCollapsed": false,
    "workspace": "overview",
    "settingsSection": "branding",
    "room": "",
    "auditAutoRefresh": true,
    "auditPageSize": 100,
    "overviewCollapsed": {
      "attention": false,
      "upcoming": false,
      "manual": false
    }
  }
}
```

### `POST /api/auth/change-password`

需要登录。修改当前账号密码。

请求：

```json
{ "oldPassword": "旧密码", "newPassword": "新密码" }
```

| 状态 | 说明 |
| --- | --- |
| `204` | 修改成功 |
| `400` | 原密码不正确、账号已禁用（`{ "detail": "…" }`），或新密码长度不符合角色要求（管理员 12–128、其他角色 8–128，ProblemDetails） |

## 7. 用户管理

以下端点全部要求 `admin`。

### `GET /api/users`

按用户名升序返回账号，不含密码哈希或盐：

```json
[
  {
    "id": "8c0f7a2e-2d43-4c8b-9a5e-1f2b3c4d5e6f",
    "username": "admin",
    "role": "admin",
    "roleDisplayName": "管理员",
    "isActive": true,
    "createdAt": "2026-01-01T08:00:00+00:00"
  }
]
```

### `POST /api/users`

请求：

```json
{
  "username": "operator1",
  "password": "至少8位密码（管理员至少12位）",
  "role": "operator",
  "isActive": true
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `username` | string | 必填，≤ 60 字符，去首尾空白，不能包含控制字符，全局唯一 |
| `password` | string | 必填；管理员 12–128 字符，其他角色 8–128 字符 |
| `role` | string | `admin` / `operator` / `viewer` |
| `isActive` | bool | 是否启用 |

响应：`201 Created`，`Location: /api/users/{id}`，响应体为 `UserDto`。用户名重复返回 `409`；角色无效、密码不合规返回 `400`。

### `PUT /api/users/{id}`

部分更新，`null` 字段表示不修改：

```json
{ "password": null, "role": "viewer", "isActive": true }
```

限制：

- 不能修改自己的角色，也不能禁用自己的账号（`409`）。
- 至少保留一名启用的管理员：禁用或降级最后一名启用管理员时返回 `409`。
- 密码非空时需满足角色要求：管理员 12–128 字符，其他角色 8–128 字符；把账号提升为管理员时按新角色校验。

响应：`200` + `UserDto`；账号不存在返回 `404`（ProblemDetails，`detail` 为「用户不存在，可能已被删除。」）。

### `DELETE /api/users/{id}`

删除账号，返回 `204`。不能删除自己的账号，也不能删除最后一名启用的管理员（`409`）；账号不存在返回 `404`（ProblemDetails，含中文 `detail`）。

## 8. 楼栋与楼层

楼栋与楼层是教室位置的可选值来源；教室保存的是楼栋、楼层**名称快照**，因此重命名会同步更新所属教室。

### `GET /api/buildings`

任意登录用户。按楼栋名称升序；楼层按数字感知顺序排列（例如 `2F` 在 `10F` 前）：

```json
[
  {
    "id": "…",
    "name": "A楼",
    "floors": [
      { "id": "…", "name": "1F" },
      { "id": "…", "name": "2F" }
    ]
  }
]
```

### `POST /api/buildings`

仅 `admin`。

```json
{ "name": "A楼", "floorCount": 5 }
```

名称必填、≤ 60 字符、全局唯一。`floorCount` 可选，取值 0–100；大于 0 时在同一事务中自动创建楼层，省略或为 0 时不创建楼层。自动楼层沿用站点已有命名习惯（如 `1楼`、`1层` 或 `1F`），新站点默认 `1楼`…`N楼`。响应：`201 Created`，`Location: /api/buildings/{id}`，返回 `{ id, name }`。重名返回 `409`，楼层数越界返回 `400`。

### `PUT /api/buildings/{buildingId}`

仅 `admin`。重命名为新名称时同步更新该楼栋下所有教室的 `building` 字段。名称未变化返回 `204`；重名返回 `409`；不存在返回 `404`。

### `DELETE /api/buildings/{buildingId}`

仅 `admin`。楼栋下仍有教室时返回 `409` 并提示数量；成功返回 `204`。删除楼栋会级联删除其楼层。

### `POST /api/buildings/{buildingId}/floors`

仅 `admin`。

```json
{ "name": "1F" }
```

同一楼栋内楼层名称唯一。响应：`201 Created`，`Location: /api/floors/{id}`，返回 `{ id, buildingId, name }`。

### `PUT /api/floors/{floorId}`

仅 `admin`。重命名时同步更新楼栋内该楼层下所有教室的 `floor` 字段。返回 `204`。

### `DELETE /api/floors/{floorId}`

仅 `admin`。楼层下仍有教室时返回 `409`；成功返回 `204`。

## 9. 教室

### `GET /api/rooms`

任意登录用户。返回控制台所需的完整教室树，每个教室按其唯一中控连接展开控制点与状态快照：

```json
[
  {
    "id": "…",
    "name": "R101",
    "building": "A楼",
    "floor": "1F",
    "version": 2,
    "stateEpoch": "8f14e45fceea167a5a36dedd4bea2543",
    "stateVersion": 37,
    "camera": {
      "cameraRtspUrl": "rtsp://192.168.1.64:554/stream",
      "cameraUsername": "admin",
      "cameraWebRtcUrl": "/api/rooms/{roomId}/camera/whep"
    },
    "controller": {
      "id": "…",
      "name": "Crestron 中控",
      "adapterType": "crestron-cip",
      "host": "192.168.1.20",
      "port": 41794,
      "ipid": 3,
      "enabled": true,
      "isOnline": true,
      "lastError": null,
      "joins": [
        {
          "id": "…",
          "name": "上课",
          "sendJoinNumber": 5,
          "stateJoinNumber": 6,
          "enableJoinNumber": 0,
          "showConfirmationPopup": true,
          "version": 1,
          "stateSnapshot": { "digitalValue": false, "lastReportedAtUtc": null },
          "enableSnapshot": null
        }
      ]
    }
  }
]
```

说明：

- `joins` 仅包含数字控制点，按 `sortOrder` 升序、名称次序排列。
- `stateSnapshot.digitalValue` 为 `false` 表示低电平/关闭；从未上报过的 Join 同样返回 `false`，`lastReportedAtUtc` 为 `null`。
- 未配置使能 Join（`enableJoinNumber <= 0`）时 `enableSnapshot` 为 `null`。
- 未接入中控的教室 `controller` 为 `null`。
- 未接入网络摄像头的教室 `camera` 为 `null`，`cameras` 为空数组；`cameras` 列出教室内全部摄像头，`camera` 保留为首个摄像头兼容旧版。接口返回 RTSP URL、用户名与 MediaMTX WebRTC 播放地址，不返回摄像头密码。
- 教室按名称升序返回；分组与排序由前端完成。
- `stateEpoch` 标识服务端本次进程的状态流；`stateVersion` 是该教室最近一次推送的版本号。两者与实时事件中的同名字段对应。

### `GET /api/rooms/{roomId}/state`

任意登录用户。返回单个教室的最新状态快照，用于实时事件版本跳号（如客户端缓冲区溢出）或重连后补齐；不包含配置变更。

```json
{
  "roomId": "…",
  "epoch": "8f14e45fceea167a5a36dedd4bea2543",
  "version": 37,
  "controller": {
    "id": "…",
    "isOnline": true,
    "lastError": null,
    "updatedAtUtc": "2026-12-13T07:30:00+00:00",
    "joins": [
      {
        "id": "…",
        "name": "上课",
        "sendJoinNumber": 5,
        "stateJoinNumber": 6,
        "enableJoinNumber": 0,
        "showConfirmationPopup": true,
        "version": 1,
        "stateSnapshot": { "digitalValue": false, "lastReportedAtUtc": null },
        "enableSnapshot": null
      }
    ]
  }
}
```

- 未接入中控时 `controller` 为 `null`。
- 客户端应比较 `epoch`：与本地不一致说明服务端已重启，应按 `GET /api/rooms` 整体校准。

### `POST /api/rooms`

仅 `admin`。创建教室，楼栋与楼层必须已在配置页定义。

```json
{ "name": "R101", "building": "A楼", "floor": "1F" }
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `name` | string | 必填，≤ 120 字符；同一楼栋同一楼层内唯一（重名返回 `409`） |
| `building` | string | 必填，≤ 60 字符，必须存在于 `/api/buildings` |
| `floor` | string | 必填，≤ 60 字符，必须属于该楼栋 |

响应：`201 Created`，`Location: /api/rooms/{id}`，正文只包含 `{ "id", "name", "building", "floor", "version" }`（不返回摄像头等内部字段）。楼栋/楼层未定义时返回 `400`。

### `PUT /api/rooms/{roomId}`

仅 `admin`。请求体同创建，可附带 `version`（`GET /api/rooms` 返回的乐观并发版本）；版本落后时返回 `409` 并提示刷新。返回 `204`；教室不存在返回 `404`，与同楼层其他教室重名返回 `409`。

### `DELETE /api/rooms/{roomId}`

仅 `admin`。可附带查询参数 `?version={version}` 做乐观并发校验。删除教室时一并删除其控制点、状态快照，以及指向这些控制点的定时任务与执行记录。返回 `204`。

### `PUT /api/rooms/{roomId}/camera`

仅 `admin`。配置教室的可选 RTSP 网络摄像头；`rtspUrl` 留空表示删除摄像头，并清空其余字段。RoomControl 将输入源注册到 MediaMTX。返回 `204`。

```json
{
  "rtspUrl": "rtsp://192.168.1.64:554/stream",
  "username": "admin",
  "password": "camera-pass"
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `rtspUrl` | string | 必填；空串表示删除。≤ 2048 字符，必须是 RTSP URL；不允许嵌入认证信息或片段。仅 `/cam/realmonitor` 路径允许查询参数 `channel`（1–99）和 `subtype`（0 或 1），两者各一次，不允许其他参数 |
| `username` | string | 可空，≤ 120 字符 |
| `password` | string | 可空，≤ 200 字符；**留空表示沿用已保存的密码**（接口不回显密码）。密码在数据库中加密保存 |

参数非法返回 `400`，教室不存在返回 `404`，MediaMTX 控制 API 不可用或拒绝修改时返回 `503`。摄像头密码不会出现在房间列表响应中。

### `GET /api/rooms/{roomId}/camera/ptz-capability`

仅 `operator` 或 `admin`。优先通过 ONVIF `GetCapabilities` 与 `GetProfiles` 检查 PTZ；不支持或检测失败时尝试海康 ISAPI 通道能力。两者均使用配置中的用户名和密码及 HTTP 80 端口，结果不缓存于浏览器。海康标准 RTSP 路径中的通道号用于 ISAPI，其他路径使用旧配置的通道号（默认 1）。

```json
{ "supportsPtz": true }
```

摄像头未配置或教室不存在时返回 `404`；无法完成检测时返回 `503`。两种方式均确认不支持时返回 `200` 且 `supportsPtz` 为 `false`。

### `POST /api/rooms/{roomId}/camera/ptz`

仅 `operator` 或 `admin`。要求摄像头已配置且支持 ONVIF 或海康 ISAPI PTZ；发送 `moving: true` 开始连续移动，`moving: false` 停止当前移动，客户端需在按住期间续发。ONVIF 命令设置 5 秒设备超时；ISAPI 连续移动由服务端在 5 秒无续发后尝试发送停止指令，服务端退出或与摄像头断网时无法保证自动停止。

```json
{ "direction": "Up", "moving": true }
```

`direction` 可为 `Up`、`Down`、`Left`、`Right`、`ZoomIn` 或 `ZoomOut`。移动与停止成功返回 `204`；不支持 PTZ 或请求方向无效返回 `400`，教室/摄像头不存在返回 `404`，认证失败或设备不可达返回 `503`。停止请求也需带上当前方向值。

### 摄像头 PTZ 预置位

仅 `operator` 或 `admin`。`PUT /api/rooms/{roomId}/camera/ptz/presets/{presetId}` 保存当前位置，`POST /api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall` 调用，编号为 1–6，无需请求体。保存会覆盖对应的已有预置位。预置位名称为“教室名称 预置位号”，例如教室 `A101` 的 1 号预置位为 `A101 1`。ONVIF 仅按此名称匹配，不再匹配旧名称 `RoomControl N` 或数字 token；海康 ISAPI 使用教室名称保存预置位名称并使用设备对应编号。设备还需支持预置位操作。

成功返回 `204`；编号无效、不支持 PTZ 或 ONVIF 预置位不存在返回 `400`；教室/摄像头不存在返回 `404`；设备不可达、拒绝操作或响应无效返回 `503`。

### `GET /api/camera/recording-rooms`

任意登录用户可读取正在录像的教室 ID 数组，不包含录像文件或会话详情；系统总览用于显示录像状态。

### `GET /api/camera/recordings`

仅 `admin` / `operator`。可选查询参数 `building`、`floor`、`roomId`、`startUtc`、`endUtc` 同时生效；`startUtc` 和 `endUtc` 为带时区的时间，按录像开始时间筛选，分别包含开始边界和不包含结束边界。两者同时指定时开始必须早于结束。不传参数时返回全部录像，按开始时间倒序。每条返回 `roomId`、`roomName`、`building`、`floor`、当前用户是否可删除的 `canDelete` 及 `recording`（包括录像状态、时间和片段列表）。删除和下载仍使用对应的教室 ID。

### 删除录像

`DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}` 将指定片段移入回收站，并保留会话和其他片段；`admin` 可删除所有录像，`operator` 只能删除自己录制的录像，越权返回 `403`，正在录制的会话返回 `409`。升级前未记录账号 ID 的录像仅管理员可删除。最后一个片段删除后会保留空会话。

仅 `admin` 可调用 `DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}` 将会话中登记的片段移入回收站并删除会话。传入 `onlyIfEmpty=true` 时只删除空记录；目录包含未登记的文件时返回 `409`，避免遗失文件。文件实际保留在原录像目录。

回收站列表和恢复接口供 `admin` / `operator` 使用；操作员可查看全部记录，但只能恢复自己删除的录像。其他回收站接口仅管理员可用：

| 方法 | 路径 | 用途 |
| --- | --- | --- |
| GET | `/api/camera/recordings/trash` | 列出文件、删除时间、预计到期时间和可恢复状态 |
| DELETE | `/api/camera/recordings/trash` | 清空回收站；失败或中断时部分文件可能已删除 |
| GET / PUT | `/api/camera/recordings/trash/settings` | 读取或设置 `retentionDays`（1–3650，默认 7） |
| GET | `/api/camera/recordings/trash/{trashId}` | 下载回收站文件 |
| POST | `/api/camera/recordings/trash/{trashId}/restore` | 恢复文件；原教室不存在时返回 `409` |
| DELETE | `/api/camera/recordings/trash/{trashId}` | 永久删除文件和记录；文件或目录已不存在时仍删除记录 |

保留天数对已有条目动态生效；清理在启动时及每日 03:10（站点时区）运行。删除教室或导入配置时，已完成录像进入回收站；存在正在录像的会话时返回 `409`。

### `POST /api/rooms/{roomId}/camera/whep` 与 `DELETE /api/rooms/{roomId}/camera/whep/{sessionId}`

仅 `operator` 或 `admin`。`POST` 请求体为 SDP offer（`application/sdp`，需包含 `v=0`），服务端确保 MediaMTX 路径已配置后签发短时教室绑定播放令牌并转发 WHEP，返回 `201 Created`、SDP answer 以及同源 `Location` 会话地址；媒体地址与播放令牌不会暴露给浏览器。`DELETE` 关闭本地会话并尽力通知 MediaMTX 清理，仅创建者或管理员可关闭对应会话。旧 `/api/rooms/{roomId}/camera/webrtc` 302 跳转端点已删除。MediaMTX 不可用时返回 `503` 或 `504`；未配置摄像头或教室不存在时返回 `404`；并发会话过多时返回 `429`。

## 10. 中控连接

### `GET /api/controller-types`

任意登录用户。返回可选的适配器类型及新建连接时的默认参数；界面只允许从中选择，中控显示名称由类型决定：

```json
[
  {
    "key": "crestron-cip",
    "displayName": "Crestron 中控",
    "description": "CIP 协议 · Crestron 中控",
    "defaultHost": "",
    "defaultPort": 41794,
    "defaultIpid": 3
  }
]
```

协议细节见 [controller-protocols/](./controller-protocols/README.md)。

### `POST /api/rooms/{roomId}/controller`

仅 `admin`。为教室接入一台中控；每间教室最多一台。

```json
{
  "adapterType": "crestron-cip",
  "host": "192.168.1.20",
  "port": 41794,
  "ipid": 3
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `adapterType` | string | 必须为 `/api/controller-types` 中的 `key` |
| `host` | string | 必填，≤ 255 字符 |
| `port` | int | 1–65535，CIP Raw 默认 41794 |
| `ipid` | int | 0–254 |

响应：`201 Created`，`Location: /api/controllers/{id}`：

```json
{
  "id": "…",
  "roomId": "…",
  "name": "Crestron 中控",
  "adapterType": "crestron-cip",
  "host": "192.168.1.20",
  "port": 41794,
  "ipid": 3,
  "enabled": true
}
```

教室已有中控时返回 `409`。新接入的中控默认启用，后台连接管理器在 5 秒内开始连接，并在失败时指数退避重试（2 秒起，上限 30 秒）。

### `PUT /api/controllers/{controllerId}`

仅 `admin`。更新连接参数与启用状态，返回 `204`。`enabled=false` 会停止后台连接；参数变化会重建连接。

```json
{
  "adapterType": "crestron-cip",
  "host": "192.168.1.21",
  "port": 41794,
  "ipid": 3,
  "enabled": true
}
```

### `DELETE /api/controllers/{controllerId}`

仅 `admin`。删除中控及其控制点、状态快照和相关定时任务，返回 `204`。

### `GET /api/controllers/{controllerId}/traffic`

仅 `admin`。返回该中控最近保留的原始收发报文与连接事件（最多 200 条，按时间升序），用于「教室操作 · 通讯数据」面板打开时回填历史；后续实时报文通过实时通道的 `controllerTraffic` 事件推送。`direction` 为 `in`（设备上报）、`out`（服务端下发）或 `event`（连接生命周期：开始连接、已连接、连接超时、连接失败、连接断开，此时 `hex` 为空字符串）。

```json
[
  {
    "controllerId": "…",
    "sequence": 128,
    "timestampUtc": "2026-12-08T12:00:00.123+00:00",
    "direction": "in",
    "summary": "Join 6 = 高电平",
    "hex": "05 00 06 00 00 03 00 05 00"
  }
]
```

| 字段 | 说明 |
| --- | --- |
| `direction` | `in` 为设备上报，`out` 为服务端下发 |
| `summary` | 协议解码后的可读摘要；无法解析时为原始长度说明 |
| `hex` | 原始字节的十六进制表示，字节间以空格分隔 |
| `sequence` | 进程内单调递增序号，用于合并快照与实时推送 |

缓存只保存在内存中，进程重启后清空；中控被删除时同时丢弃。

### `DELETE /api/controllers/{controllerId}/traffic`

仅 `admin`。清空该中控在服务端内存中的通讯数据缓存，返回 `204`。清空后，通讯数据面板再次打开时不会回填历史报文，直到新的报文通过实时通道推送或缓存接口重新写入。

## 11. 控制点

控制点（Join 映射）关联中控的发送 Join 和状态接收 Join。数字控制点额外支持可选使能 Join；模拟和串口控制点通过后端 API 设置值。

### `POST /api/controllers/{controllerId}/joins`

仅 `admin`。

```json
{
  "name": "上课",
  "kind": "Digital",
  "sendJoinNumber": 5,
  "stateJoinNumber": 6,
  "enableJoinNumber": 0,
  "showConfirmationPopup": true
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `kind` | string | `Digital`（默认）、`Analog` 或 `Serial` |
| `name` | string | 必填，≤ 120 字符；同一中控内唯一（重名返回 `409`） |
| `sendJoinNumber` | int | 数字 1–32768；模拟/串口 1–65536；同一中控同类型内唯一 |
| `stateJoinNumber` | int | 与 `sendJoinNumber` 使用相同的类型范围 |
| `enableJoinNumber` | int \| null | 数字：`0` 或 1–32768；模拟/串口必须为 `0` 或 `null` |
| `showConfirmationPopup` | bool | 默认 `true`；控制台发送指令与删除控制点前是否二次确认 |

新控制点自动排到列表末尾（`sortOrder` = 当前最大值 + 1）。响应：`201 Created`，`Location: /api/joins/{id}`：

```json
{
  "id": "…",
  "controllerId": "…",
  "name": "上课",
  "kind": "Digital",
  "sendJoinNumber": 5,
  "stateJoinNumber": 6,
  "enableJoinNumber": 0,
  "showConfirmationPopup": true
}
```

发送 Join 已被占用返回 `409`，`detail` 指明占用该 Join 的控制点名称。

### `GET /api/controllers/{controllerId}/joins`

仅 `admin`。列出该中控全部类型的映射，按 `sortOrder`、名称排序；每项包含 `kind`、发送/状态 Join 配置、`stateValue`、`stateLastReportedAtUtc` 和可选 `enableValue`。数字状态未上报时 `stateValue` 为 `false`；模拟或串口状态未上报时为 `null`。中控不存在返回 `404`。

### `PUT /api/joins/{mappingId}`

仅 `admin`。请求体与创建相同，可附带 `version` 做乐观并发校验，返回 `204`；控制点名称或发送 Join 与其他控制点冲突、版本落后时返回 `409`。

### `GET /api/joins/{mappingId}/state`

任意已登录用户可读取对应类型状态。`value` 为数字 Join 的布尔值、模拟 Join 的 0–65535 数值、串口 Join 的文本；模拟/串口尚未上报时为 `null`，数字尚未上报时为 `false`。返回 `lastReportedAtUtc` 表示最近一次设备上报时间。

### `DELETE /api/joins/{mappingId}`

仅 `admin`。可附带查询参数 `?version={version}` 做乐观并发校验。删除控制点，同时删除指向它的定时任务与执行记录，返回 `204`。

### `PUT /api/controllers/{controllerId}/joins/order`

仅 `admin`。配置页拖拽排序后提交该中控**全部**控制点的新顺序，必须不重不漏：

```json
{ "mappingIds": ["…第一个…", "…第二个…", "…第三个…"] }
```

返回 `204`。中控不存在或没有控制点时返回 `404`；集合不完整或包含未知 ID 时返回 `400`。

### `POST /api/joins/{mappingId}/copy`

仅 `admin`。把单个控制点复制到其他教室的中控，复制名称、发送/状态/使能 Join 与确认设置；目标上发送 Join 相同的既有控制点会被删除（连同其定时任务）。

```json
{ "controllerIds": ["…目标中控1…", "…目标中控2…"] }
```

响应：`200`：

```json
{ "copiedCount": 2 }
```

至少需要一个不同于源中控的目标（`400`）；目标不存在返回 `404`。

### `POST /api/controllers/{controllerId}/joins/copy-all`

仅 `admin`。把该中控的全部控制点按当前顺序复制到目标中控；目标教室原有控制点会先全部删除（连同其定时任务）。

```json
{ "controllerIds": ["…目标中控…"] }
```

响应：`200`：

```json
{ "copiedCount": 1, "controlPointCount": 6 }
```

源中控不存在返回 `404`；源教室没有控制点返回 `409`。

## 12. 控制指令

### `POST /api/joins/{mappingId}/pulse`

`operator` 或 `admin`。向发送 Join 下发一次脉冲并请求中控刷新状态；指令写入连接后返回 `202 Accepted`，设备实际状态以后续上报的 Join 值为准（通过实时通道推送，或重新拉取 `GET /api/rooms`）。

失败语义：

| 状态 | 场景 |
| --- | --- |
| `404` | 控制点不存在 |
| `503` | 中控离线或未连接；连接在发送过程中断开 |
| `409` | 控制点不是数字类型，或配置了使能 Join 且该 Join 当前不是高电平 |

使能规则：

- 使能 Join 为 `0`（未配置）时始终允许人工操作。
- 配置后需中控上报高电平才允许操作；每次建立连接后使能状态先重置为低电平，等待设备重新上报。
- 使能 Join 只限制人工操作，不影响定时任务。

### `POST /api/joins/{mappingId}/analog`

`operator` 或 `admin`。仅适用于 `Analog` 控制点。请求体 `{ "value": 0..65535 }`，设置映射的发送 Join，写入成功返回 `202 Accepted`。值越界、类型不匹配返回 `400`/`409`；中控离线返回 `503`。

### `POST /api/joins/{mappingId}/serial`

`operator` 或 `admin`。仅适用于 `Serial` 控制点。请求体 `{ "value": "ASCII text" }`，文本最多 247 个 ASCII 字节；设置映射的发送 Join，写入成功返回 `202 Accepted`。类型不匹配返回 `409`，非 ASCII 或长度超限返回 `400`，中控离线返回 `503`。

## 13. 定时任务

一个定时任务可作用于多间教室的控制点（界面按同名控制点对齐），所有目标共享 `groupId`，每个目标各自拥有独立执行记录。任务按站点时区执行。

### 任务定义请求

创建与修改共用同一结构：

```json
{
  "joinMappingIds": ["…控制点1…", "…控制点2…"],
  "name": "早间开机",
  "kind": "Weekly",
  "runAtLocal": null,
  "weekdayMask": 62,
  "localTime": "08:00:00"
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `joinMappingIds` | GUID[] | 至少一项；可跨教室；重复项自动去重 |
| `name` | string | 必填，≤ 120 字符；不得与其他定时任务重名（重名返回 `409`） |
| `kind` | string | `Once`（一次性）或 `Weekly`（按周重复） |
| `runAtLocal` | string \| null | `kind=Once` 时必填，站点时区墙上时间（如 `2026-11-24T08:00:00`），必须晚于当前时间；`Weekly` 时忽略 |
| `weekdayMask` | int | `kind=Weekly` 时必填，1–127 位掩码 |
| `localTime` | string | `kind=Weekly` 时必填，`HH:mm:ss`，范围 `00:00:00`–`23:59:59` |

**星期位掩码**：位号与 `DayOfWeek` 一致，从周日开始。

| 位 | 1 | 2 | 4 | 8 | 16 | 32 | 64 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 星期 | 周日 | 周一 | 周二 | 周三 | 周四 | 周五 | 周六 |

例如工作日为 `2+4+8+16+32 = 62`，每天为 `127`。

**响应结构**（创建 `201 Created`、修改 `200 OK`，`Location: /api/schedules/groups/{groupId}`）：

```json
{
  "groupId": "…",
  "targetIds": ["…目标1…", "…目标2…"],
  "name": "早间开机",
  "kind": "Weekly",
  "nextRunAtUtc": "2026-11-24T00:00:00+00:00"
}
```

### `GET /api/schedules`

任意登录用户。返回全部任务目标（按下一次执行时间升序），前端按 `groupId` 聚合展示：

```json
[
  {
    "id": "…",
    "groupId": "…",
    "joinMappingId": "…",
    "roomId": "…",
    "roomName": "R101",
    "joinName": "上课",
    "name": "早间开机",
    "enabled": true,
    "kind": "Weekly",
    "runAtUtc": null,
    "weekdayMask": 62,
    "localTime": "08:00:00",
    "nextRunAtUtc": "2026-11-24T00:00:00+00:00",
    "joinMapping": { "id": "…", "name": "上课" }
  }
]
```

`joinMapping` 为 `null` 表示控制点已不存在（历史数据），此时 `roomId` 也为 `null`。`roomName` 与 `joinName` 为创建时的名称快照。

### `PUT /api/schedules/groups/{groupId}`

`operator` 或 `admin`。以请求中的 `joinMappingIds` 覆盖整组目标：

- 保留仍在列表中的目标，更新名称、类型、时间与重复日。
- 删除的目标连同其执行记录一起删除。
- 新增的目标沿用该组当前的启用/暂停状态。

返回 `200`，结构同创建。`groupId` 不存在返回 `404`。

### `POST /api/schedules/groups/{groupId}/pause`

`operator` 或 `admin`。暂停整组：保留定义与历史，不再触发，`nextRunAtUtc` 置空。返回 `204`。

### `POST /api/schedules/groups/{groupId}/resume`

`operator` 或 `admin`。恢复整组并按当前时间重算下一次执行。一次性任务若执行时间已过，返回 `409`，需先修改执行时间。返回 `204`。

### `POST /api/schedules/groups/{groupId}/run`

`operator` 或 `admin`。立即异步触发整组全部目标执行一次，返回 `202 Accepted`：

```json
{
  "groupId": "…",
  "targetCount": 2
}
```

该操作不更改任务的周期定义、启停状态或下次计划时间；暂停中的任务组也可手动触发。每个目标的执行结果仍写入定时任务执行记录，任务组不存在返回 `404`。

### `DELETE /api/schedules/groups/{groupId}`

`operator` 或 `admin`。删除整组任务及全部执行记录，返回 `204`。

### `DELETE /api/schedules/{scheduleId}`

`operator` 或 `admin`。仅删除单个目标（某间教室）及其执行记录，返回 `204`。

### `GET /api/schedules/{scheduleId}/executions`

任意登录用户。返回该目标的最近 100 条执行记录，按计划时间倒序：

```json
[
  {
    "id": "…",
    "scheduleId": "…",
    "scheduledAtUtc": "2026-11-24T00:00:00+00:00",
    "completedAtUtc": "2026-11-24T00:00:01+00:00",
    "status": "Succeeded",
    "error": null
  }
]
```

`status` 取值：`Pending`（执行中）、`Succeeded`、`Failed`。失败原因（如中控离线）写入 `error`，不自动补发。任务目标不存在时返回空数组。

每次下发指令都会写入一条 `schedule` 分类的操作记录（动作形如「自动执行定时任务 Join 7」，对象形如「教室「A102」· 控制点「上课」· 定时任务「工作日上课」」，操作者为「系统」，成功为 `202`、失败按原因记录 `503` 等结果码）；逐教室的成功/失败仍保留在执行记录中。停机期间错过的一次性任务不产生发送指令，仍按组记为「定时任务未自动执行」。

## 14. 手动任务

手动任务把一个控制点在多间教室的同名映射聚合为一个按钮，显示在「系统总览」的「手动任务」面板。点击按钮后立即向全部目标教室下发一次脉冲，不按时间调度。

### 任务定义请求

创建（`POST /api/manual-tasks`）与修改（`PUT /api/manual-tasks/{taskId}`）共用同一结构：

```json
{
  "joinMappingIds": ["…控制点1…", "…控制点2…"],
  "name": "全场上课",
  "confirmBeforeRun": true,
  "version": 3
}
```

| 字段 | 类型 | 约束 |
| --- | --- | --- |
| `joinMappingIds` | GUID[] | 至少一项；重复项自动去重；所有控制点必须同名 |
| `name` | string | 必填，≤ 120 字符；不得与其他手动任务重名（重名返回 `409`） |
| `confirmBeforeRun` | bool | 执行前是否要求二次确认，默认 `true` |
| `version` | number | 修改时可选；传入 `GET /api/manual-tasks` 返回的版本，落后时返回 `409` |

响应（创建 `201 Created`，`Location: /api/manual-tasks/{taskId}`；修改 `200 OK`）：

```json
{
  "id": "…",
  "name": "全场上课",
  "joinName": "上课",
  "confirmBeforeRun": true,
  "sortOrder": 0,
  "targets": [
    {
      "id": "…目标1…",
      "joinMappingId": "…控制点1…",
      "roomId": "…教室1…",
      "roomName": "R101",
      "joinName": "上课",
      "controllerId": "…中控1…",
      "isOnline": true
    }
  ]
}
```

### `GET /api/manual-tasks`

任意登录用户。返回全部手动任务（按 `sortOrder`、名称排序）及目标；`targets[].roomName` 与 `joinName` 为创建时的名称快照，控制点删除后 `joinMappingId`、`roomId` 与 `controllerId` 为 `null`。

### `PUT /api/manual-tasks/{taskId}`

`operator` 或 `admin`。以请求中的 `joinMappingIds` 覆盖目标集合，名称与确认设置一并更新；执行记录保留。任务不存在返回 `404`。

### `PUT /api/manual-tasks/order`

`operator` 或 `admin`。提交全部手动任务的完整顺序（配置页拖动任务名称后触发），服务端按数组下标写入 `sortOrder`，系统总览按钮随之重排，返回 `204`。

```json
{ "taskIds": ["…任务1…", "…任务2…"] }
```

`taskIds` 必须恰好包含当前全部任务各一次，否则返回 `400`；没有任何手动任务时返回 `404`。

### `DELETE /api/manual-tasks/{taskId}`

`operator` 或 `admin`。删除任务、全部目标与执行记录，返回 `204`。

### `POST /api/manual-tasks/{taskId}/run`

`operator` 或 `admin`。逐个目标教室下发脉冲并请求刷新状态；单间失败不影响其余教室。与定时任务一致，**不受使能 Join 限制**，只要求中控在线。每次点击除写入一条汇总的 `control` 记录外，每个目标教室的下发指令各写一条操作记录（动作形如「执行手动任务 Join 5」，对象包含教室、控制点与任务名称，操作者为当前账号；成功为 `202`，失败按原因记录 `503`、`409` 等结果码）。

```json
{
  "runId": "…",
  "taskName": "全场上课",
  "startedAtUtc": "2026-11-25T03:00:00+00:00",
  "completedAtUtc": "2026-11-25T03:00:02+00:00",
  "succeededCount": 5,
  "failedCount": 1,
  "targets": [
    { "targetId": "…", "roomName": "R101", "joinName": "上课", "status": "Succeeded", "error": null },
    { "targetId": "…", "roomName": "R102", "joinName": "上课", "status": "Failed", "error": "The room controller is offline." }
  ]
}
```

任务没有目标或不存在时分别返回 `409` 与 `404`。

### `GET /api/manual-tasks/{taskId}/executions`

任意登录用户。返回最近 100 次执行摘要，按开始时间倒序：

```json
[
  {
    "id": "…",
    "manualTaskId": "…",
    "startedAtUtc": "2026-11-25T03:00:00+00:00",
    "completedAtUtc": "2026-11-25T03:00:02+00:00",
    "succeededCount": 5,
    "failedCount": 1,
    "status": "Partial",
    "error": "R102：The room controller is offline."
  }
]
```

`status` 取值：`Succeeded`（全部成功）、`Partial`（部分失败）、`Failed`（全部失败）。`error` 汇总失败教室与原因。

## 15. 操作日志

### `GET /api/logs`

仅 `admin` 与 `operator` 可查看；`viewer` 调用时返回 `403`。

服务端强制分页，默认每页 `200` 条，最大 `500` 条，避免长期运行后一次返回全部保留日志。

| 查询参数 | 类型 | 说明 |
| --- | --- | --- |
| `category` | string | 可选，取值见下表；非法值返回 `400` |
| `q` | string | 可选，按操作、对象或操作者做包含匹配；不区分 ASCII 大小写 |
| `from` | ISO 8601 时间 | 可选，起始时间（含）；晚于 `to` 时返回 `400` |
| `to` | ISO 8601 时间 | 可选，结束时间（含） |
| `limit` | int | 可选，每页条数，默认 `200`，范围 `1–500` |
| `offset` | int | 可选，跳过条数，默认 `0` |

未指定 `category`、`q`、`from`、`to` 时查询全部未过期记录。`action` 统一返回可读文案；旧记录中的「方法 + 路由」模板（含具体 ID 与附加明细）会在服务端按路由模板翻译。

| 分类 | 说明 |
| --- | --- |
| `authentication` | 登录、退出、修改密码；对象栏记录来源 IP |
| `configuration` | 站点、楼栋/楼层、教室、中控、控制点、账号变更 |
| `camera` | 摄像头云台移动/停止、变焦及预置位保存/调用；操作名会具体记录方向、停止状态或预置位编号 |
| `control` | 人工下发脉冲、模拟量与串口指令（含手动任务执行：每次点击一条汇总，每个目标教室的下发指令各一条） |
| `schedule` | 「任务」分类（历史值）：定时任务（定时任务）与手动任务的创建、修改、暂停、恢复、删除，以及定时任务的后台触发（每条下发指令一条）与停机错过的一次性任务（按任务组一条） |
| `state` | 设备上报引起的电平变化（仅在真正变化时记录） |
| `connection` | 中控连接成功/断开 |

响应按发生时间倒序；`total` 是同一筛选条件下的总条数，不受分页影响：

```json
{
  "items": [
    {
      "id": "…",
      "category": "control",
      "action": "发送 Join 5",
      "target": "教室「A楼 · 1F · R101」· 控制点「上课」",
      "actor": "operator1",
      "statusCode": 202,
      "occurredAtUtc": "2026-11-23T12:00:00+00:00"
    }
  ],
  "total": 1234,
  "limit": 200,
  "offset": 0
}
```

### `GET /api/logs/counts`

仅 `admin` 与 `operator`。返回同一日期区间与关键词下各分类的条数，供分类筛选按钮显示计数；不套用 `category` 筛选。

| 查询参数 | 类型 | 说明 |
| --- | --- | --- |
| `q` | string | 可选，与列表相同的包含匹配 |
| `from` | ISO 8601 时间 | 可选，起始时间（含） |
| `to` | ISO 8601 时间 | 可选，结束时间（含） |

```json
{
  "total": 1234,
  "categories": [
    { "category": "connection", "count": 120 },
    { "category": "control", "count": 800 }
  ]
}
```

### `GET /api/logs/days`

仅 `admin` 与 `operator`。按调用方时区汇总指定区间内有记录的日期，供操作记录页的日期选择器在日历上标记。

| 查询参数 | 类型 | 说明 |
| --- | --- | --- |
| `from` | ISO 8601 时间 | 必填，起始时间（含） |
| `to` | ISO 8601 时间 | 必填，结束时间（含）；早于 `from` 时返回 `400` |
| `utcOffsetMinutes` | int | 可选，调用方时区相对 UTC 的偏移分钟数（东八区为 `480`），范围 `-840–840`，默认 `0` |

只返回有记录的日期，按日期倒序。服务端流式归并到自然日，内存中只保留每日计数：

```json
[
  { "date": "2026-11-23", "count": 12 },
  { "date": "2026-11-21", "count": 3 }
]
```

### `GET /api/logs/settings`

仅 `admin`。读取自动清理的日志保留天数；未保存过设置时返回默认值 `60`。

```json
{ "retentionDays": 60 }
```

### `PUT /api/logs/settings`

仅 `admin`。保存保留天数并立即按新设置清理过期记录。

```json
{ "retentionDays": 30 }
```

- `retentionDays` 取值 `0–3650`；`0` 表示永久保留。超出范围返回 `400`。
- 响应返回保存后的值，形如 `{ "retentionDays": 30 }`。
- 清理任务每天凌晨 3 点（站点时区）执行，应用启动时也会清理一次；保留天数在「系统配置 · 站点设置」中设置。

## 16. 配置导入导出

备份或迁移整站配置。导出与导入只包含业务配置：站点品牌、楼栋与楼层、教室、中控、控制点、定时任务与手动任务；**不包含账号、操作日志与任务执行记录**。

### `GET /api/config/export`

仅 `admin`。返回完整配置文档，可直接保存为 `.json` 文件。

- 摄像头密码默认不导出（`password` 为 `null`），避免备份文件泄露凭据。
- 需要连同摄像头密码整体恢复时，显式传入 `?includeSecrets=true`；该文件包含明文密码，应按敏感资料保管。

```json
{
  "version": 1,
  "exportedAtUtc": "2026-11-27T05:33:10+00:00",
  "branding": { "displayName": "RoomControl", "subtitle": "教室中控平台", "logoDataUrl": null },
  "buildings": [{ "name": "A 栋", "floors": ["1F", "2F"] }],
  "rooms": [
    {
      "name": "A101",
      "building": "A 栋",
      "floor": "1F",
      "controller": {
        "adapterType": "crestron-cip",
        "host": "10.0.0.10",
        "port": 41794,
        "ipid": 3,
        "enabled": true,
        "joins": [
          { "name": "开机", "kind": "Digital", "sendJoinNumber": 1, "stateJoinNumber": 2, "enableJoinNumber": 0, "showConfirmationPopup": true }
        ]
      },
      "camera": {
        "host": "192.168.1.64",
        "port": 554,
        "channel": 1,
        "stream": 2,
        "username": "admin",
        "password": null,
        "rtspUrl": "rtsp://192.168.1.64:554/stream"
      }
    }
  ],
  "schedules": [
    {
      "name": "工作日开机",
      "kind": "Weekly",
      "runAtUtc": null,
      "weekdayMask": 31,
      "localTime": "08:00:00",
      "enabled": true,
      "targets": [{ "building": "A 栋", "floor": "1F", "room": "A101", "join": "开机" }]
    }
  ],
  "manualTasks": [
    {
      "name": "一键开机",
      "confirmBeforeRun": true,
      "targets": [{ "building": "A 栋", "floor": "1F", "room": "A101", "join": "开机" }]
    }
  ]
}
```

- 教室与任务目标均以**名称**引用，不含数据库 ID，因此可以导入到另一个实例。
- `rooms[].controller.joins` 的数组顺序即控制台按钮顺序。
- `rooms[].camera` 为首个摄像头兼容字段，`rooms[].cameras` 列出该教室的全部摄像头并带 `name`；未接入摄像头的教室两者均为 `null` / 省略。`password` 默认脱敏为 `null`，传入 `includeSecrets=true` 时才返回明文密码。
- 新版摄像头配置使用 `rtspUrl`；仍可导入仅含 `camera` 的旧版文档及 `host`、`channel`、`stream` 字段并转换为海康常见 RTSP 路径。
- `schedules` 表示任务**组**：每条记录对应共享 `groupId` 的同一计划，`targets` 列出覆盖的教室控制点；组内全部目标启用时 `enabled` 为 `true`。
- 无法解析控制点的旧任务目标不会写入导出文件。

### `POST /api/config/import`

仅 `admin`。请求体为 `GET /api/config/export` 返回的文档。

- **整体替换**：先清空现有楼栋、楼层、教室、中控、控制点、定时任务与手动任务（含其执行记录），再按文件重建；`siteSettings` 只覆盖名称、副标题与 Logo，日志保留天数保持不变。账号与操作日志不受影响。
- `version` 必须为 `1`，否则返回 `400`。
- 逐项校验名称长度、Join 范围、位置引用、同名控制点等规则；任一项不合法时返回 `400`，且不修改数据库。
- 已过期的一次性任务以**停用**状态导入，不会在导入后立即补发。
- 导入成功后重建 Quartz 调度，并由后台连接服务按最新配置重新连接中控。
- 请求体上限放宽到 16 MB，可容纳带 Logo 的完整配置。
- 响应为导入后的数量摘要：

```json
{ "buildingCount": 1, "roomCount": 2, "controllerCount": 2, "joinCount": 2, "scheduleCount": 2, "manualTaskCount": 1, "cameraCount": 2 }
```

导入写入一条 `configuration` 分类的操作记录（动作「导入配置」）；界面上需管理员二次确认后才会提交。

## 17. 实时推送（WebSocket）

- 地址：`/ws/control`，纯 WebSocket 文本通道，协议细节（握手、消息信封、心跳、关闭码）见 [realtime-protocol.md](./realtime-protocol.md)。
- 与 REST 共用 Cookie 会话；请求与响应均为 UTF-8 JSON 文本帧。
- 客户端只需订阅关心的教室，服务端按订阅关系推送，避免无关教室的状态推送到所有终端；连接建立时应使用 `subscribe.rooms` 批量订阅全部已加载教室。
- 若账号在长连接期间被禁用、删除、降权或改密，服务端会立即断开连接；下一次订阅操作前也会重新校验，失效时以 `4401` 关闭连接。

### 客户端消息

| 类型 | 参数 | 说明 |
| --- | --- | --- |
| `subscribe.room` | `roomId: string` | 订阅教室 `roomId` 的状态事件；教室不存在返回 `not_found` |
| `subscribe.rooms` | `roomIds: string[]` | 批量订阅教室（单条最多 1000 个），仅订阅存在的教室、忽略不存在的 ID |
| `unsubscribe.room` | `roomId: string` | 取消订阅该教室 |
| `subscribe.traffic` | `controllerId: string` | 订阅中控原始通讯；仅 `admin`，其他角色收到 `forbidden` 错误 |
| `unsubscribe.traffic` | `controllerId: string` | 取消订阅该中控通讯 |
| `ping` / `pong` | 无 | 心跳探测与应答 |

请求可携带 `requestId`，服务端以 `ack` 或 `error` 回应同一 `requestId`。自动重连后必须重新发送所有 `subscribe.room`；正在监视通讯时还需重新发送 `subscribe.traffic`。服务端不保留已断开连接的订阅。

### 服务端事件

事件以 `{"type":"event","event":"<事件名>","payload":{...}}` 封装，以下为各事件 `payload` 的字段与结构。

**`joinStateChanged`**：数字 Join 的最近值发生变化，或状态回放结束后将未上报的状态 Join 纠偏为低电平。

```json
{
  "controllerId": "…",
  "roomId": "…",
  "mappingIds": ["…控制点1…"],
  "kind": "digital",
  "joinNumber": 6,
  "value": true,
  "lastReportedAtUtc": "2026-11-23T12:00:00+00:00",
  "epoch": "8f14e45fceea167a5a36dedd4bea2543",
  "version": 38
}
```

- `mappingIds` 包含该信号类型中状态接收为该 `joinNumber` 的控制点；数字类型也包含使能接收映射。
- `kind` 是 `digital`、`analog` 或 `serial`；`value` 分别为布尔值、0–65535 数值或文本。
- `epoch` 是服务端进程的状态流标识；`version` 是该教室单调递增的事件版本。
- 客户端应据此更新对应控制点的 `stateSnapshot` 或 `enableSnapshot`，无需整表刷新；若 `version` 跳号则调用 `GET /api/rooms/{roomId}/state` 补齐。

**`joinValueChanged`**：模拟或串口 Join 的最近值发生变化，字段结构与 `joinStateChanged` 相同；`kind` 为 `analog` 或 `serial`，`value` 分别为整数或文本。该事件与数字状态事件分离，保持既有数字控制台的事件处理兼容。

**`controllerStatusChanged`**：中控连接状态变化（连接成功、断开、重连失败）。

```json
{
  "controllerId": "…",
  "roomId": "…",
  "isOnline": false,
  "lastError": "Connection refused",
  "updatedAtUtc": "2026-11-23T12:00:00+00:00",
  "epoch": "8f14e45fceea167a5a36dedd4bea2543",
  "version": 39
}
```

**`controllerTraffic`**：管理员订阅的中控收到、发出原始报文或产生连接生命周期事件时推送；只有发送过对应 `subscribe.traffic` 的连接会收到。连接事件使用 `direction: "event"` 且 `hex` 为空字符串。

```json
{
  "controllerId": "…",
  "sequence": 129,
  "timestampUtc": "2026-12-08T12:00:01.456+00:00",
  "direction": "out",
  "summary": "按键 Join 5 按下；按键 Join 5 释放",
  "hex": "05 00 06 00 00 03 27 04 00 05 00 06 00 00 03 27 04 80"
}
```

```json
{
  "controllerId": "…",
  "sequence": 130,
  "timestampUtc": "2026-12-08T12:00:02.000+00:00",
  "direction": "event",
  "summary": "已连接",
  "hex": ""
}
```

- `direction`：`in` 为设备上报，`out` 为服务端下发，`event` 为连接生命周期记录（此时 `hex` 为空字符串）。
- `summary` 为协议解码摘要或连接事件描述；一次写入包含多帧时以中文分号连接。
- 仅 `admin` 可发送 `subscribe.traffic`；其他角色会收到 `forbidden` 错误。
- 打开监视面板时应先调用 `GET /api/controllers/{controllerId}/traffic` 回填最近缓存，再订阅实时推送；两者用 `sequence` 合并去重。

### 断线与推送丢失

推送只覆盖“变化”，服务端不补发断线、握手或重连期间的事件；状态已先落库再推送，推送失败只记录服务端日志，不会回滚状态。通讯监视同样不补发，断线重连后应重新订阅并调用通讯缓存接口回填。

客户端应记录每个教室的 `epoch` 与 `version`：

- 同一 `epoch` 内 `version` 连续递增；出现跳号时调用 `GET /api/rooms/{roomId}/state` 补齐单个教室。
- `epoch` 与本地不一致说明服务端已重启，应调用 `GET /api/rooms` 整体校准。
- 首次订阅、重新订阅、自动重连以及从后台恢复时，也应至少校准一次；自动重连持续失败时继续按退避重试连接，避免界面长期停留在旧状态。

## 18. 数据模型

本节描述接口字段（DTO）。数据库物理表结构、索引、级联删除与列名映射见 [docs/database.md](./database.md)。

### Room

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | guid | 教室 ID |
| `name` | string | 教室名称（≤ 120） |
| `building` | string | 楼栋名称快照（≤ 60） |
| `floor` | string | 楼层名称快照（≤ 60） |
| `stateEpoch` | string | 服务端进程的状态流标识；重启后变化 |
| `stateVersion` | int | 该教室最近一次状态推送的版本号，没有推送过时为 `0` |
| `camera` | object \| null | 首个网络摄像头（见下），未接入时为 `null` |
| `cameras` | array | 教室内接入的全部网络摄像头（`RoomCamera` 列表） |
| `controller` | object \| null | 唯一中控连接 |

### RoomCamera

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | guid | 摄像头主键；旧版兼容数据的 `camera` 视图可能为空 GUID |
| `name` | string | 摄像头名称（同一教室内唯一） |
| `cameraRtspUrl` | string | RTSP 地址（不含认证信息）；仅管理员返回，其他角色为空串 |
| `cameraUsername` | string | 登录用户名（≤ 120）；仅管理员返回，其他角色为空串 |
| `cameraWebRtcUrl` | string | 同源 WHEP 播放代理地址；`cameras[]` 中为 `/api/rooms/{roomId}/cameras/{cameraId}/whep`，旧版 `camera` 为 `/api/rooms/{roomId}/camera/whep` |

密码只保存不返回，因此响应中没有密码字段。中控 `host`、`port`、`ipid` 同样仅管理员返回。

### Controller

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | guid | 中控 ID |
| `roomId` | guid | 所属教室 |
| `name` | string | 由适配器类型决定 |
| `adapterType` | string | 适配器键，如 `crestron-cip` |
| `host` / `port` | string / int | 中控网络地址 |
| `ipid` | int | CIP 标识（0–254） |
| `enabled` | bool | 连接是否启用 |
| `isOnline` | bool | 当前是否已连接 |
| `lastError` | string \| null | 最近一次连接错误 |
| `joins` | array | 数字控制点（`GET /api/rooms`） |

### JoinMapping

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | guid | 控制点 ID |
| `name` | string | 显示名称（≤ 120） |
| `sendJoinNumber` | int | 下发脉冲的 Join |
| `stateJoinNumber` | int | 状态反馈 Join |
| `enableJoinNumber` | int | 使能 Join，`0` 表示未配置 |
| `showConfirmationPopup` | bool | 操作前是否二次确认 |
| `stateSnapshot` | object | `{ digitalValue, lastReportedAtUtc }` |
| `enableSnapshot` | object \| null | 使能 Join 快照；未配置时为 `null` |

### ControlSchedule / ScheduleExecution

字段见[定时任务](#13-定时任务)。任务定义中的 `roomName`、`joinName` 为创建时的名称快照，控制点删除后 `joinMappingId` 与 `joinMapping` 可能为空，但历史执行记录仍保留可读信息。

### ManualTask / ManualTaskExecution

字段见[手动任务](#14-手动任务)。`targets[].roomName`、`joinName` 为创建时的名称快照；执行摘要按每次按钮点击保存一条，包含成功/失败数量与失败原因汇总。

### UserDto

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | guid | 账号 ID |
| `username` | string | 用户名 |
| `role` | string | `admin` / `operator` / `viewer` |
| `roleDisplayName` | string | 中文角色名 |
| `isActive` | bool | 是否启用 |
| `createdAt` | datetime | 创建时间（UTC） |

## 19. 业务规则与生命周期

- **接入顺序**：站点品牌 → 楼栋/楼层 → 教室 → 中控 → 控制点 → 定时任务 → 手动任务。教室只能引用已定义的楼栋与楼层；重命名楼栋/楼层会同步更新教室快照，仍有教室时禁止删除楼栋/楼层。
- **一台中控对应一间教室**：唯一约束；接入第二台中控返回 `409`。
- **名称唯一**：楼栋、用户全局唯一；楼层在同一楼栋内唯一；教室在同一楼栋同一楼层内唯一；控制点在同一中控内唯一；手动任务名称全局唯一。重名时楼栋/楼层/教室/控制点/用户/手动任务均返回 `409`；楼栋、楼层、用户、教室与手动任务另有唯一索引兜底并发写入，冲突同样返回 `409`。
- **状态快照**：每个 `(控制器, Join 类型, Join 编号)` 只保存最近一次值。从未上报或服务启动后尚未收到回报时按低电平处理，不会出现“未知”状态；服务重启时清除全部在线标记并将快照重置为低电平。中控断开时保留最后一次状态与上报时间，重连后使能 Join 先重置为低电平、等待设备重新上报，普通状态 Join 由随后的状态回放刷新。
- **状态回放纠偏**：中控全量回放只上报高电平 Join；平台在回放结束标记后，把本次窗口内未上报的状态接收 Join 置为低电平并推送更新，使能 Join 不受影响。
- **删除级联**：删除控制点会删除其定时任务与手动任务目标；删除中控会删除其控制点、快照和定时任务，并删除手动任务中的对应目标；删除教室会删除中控、控制点、快照和定时任务。手动任务因此失去全部目标时会一并删除。执行记录随所属任务一起删除。
- **一次性任务**：必须设置未来时间。平台停机期间到期的一次性任务在下次启动时记为失败（`error` 说明未自动补发），不再触发。执行完成后自动停用。
- **每周任务**：按站点时区与星期掩码重复；每次执行完成后按完成时刻重算下一次。恢复暂停任务时同样重算。
- **手动任务**：一个任务只对应同名控制点，可覆盖多间教室；点击总览按钮立即逐个下发，单间失败不影响其余教室，结果按次保存。任务可配置执行前二次确认。
- **使能 Join**：只限制 `POST /api/joins/{mappingId}/pulse` 等人工单点操作，定时任务与手动任务不受限，只要求中控在线。
- **密码与账号**：密码使用 PBKDF2-SHA256（210,000 次迭代、每账号独立随机盐）存储，管理员密码 12–128 个字符、其他角色 8–128 个字符；登录时对不存在账号也执行同样的 KDF 与固定时间比较，避免通过响应差异判断账号是否存在，超长输入在 KDF 之前直接拒绝。初始管理员仅在数据库无任何账号时创建。
- **浏览器侧纵深**：所有响应带 CSP、`X-Content-Type-Options`、`X-Frame-Options`、`Referrer-Policy`、`Cross-Origin-Opener-Policy`、`Cross-Origin-Resource-Policy` 与 `X-Permitted-Cross-Domain-Policies`；HTTPS 请求额外带 HSTS。`connect-src` 默认只允许同源与当前主机的 WebSocket，特殊代理场景可用 `Security:AllowedConnectSources` 追加来源，或用 `Security:AllowAnyWebSocket=true` 放行任意 ws/wss。对 `/api` 与 `/ws` 请求校验 `Origin`，与站点不一致时返回 `403`，作为 `SameSite=Strict` Cookie 之外的 CSRF 防护；非浏览器客户端未带 `Origin` 时保持兼容。反向代理改写 `Host` 时，用 `Security:AllowedOrigins`（数组）补充浏览器实际访问的来源。
- **凭据与密钥**：摄像头密码使用 Data Protection 加密落库（`dp:v1:` 前缀），导出默认脱敏；密钥环通过 `DataProtection:KeysPath` 持久化，安装包指向 `<数据目录>\keys`，需与数据库一起备份。密钥丢失后会话失效且摄像头密码无法解密。

## 版本与兼容性

- API 的路径、字段名与枚举字符串是前后端和历史数据共享的契约，修改时需同步更新前端类型（[types.ts](../web/src/types.ts)）与本文档；`GET /api/openapi/v1.json` 会从端点元数据生成当前契约，便于比对差异。
- 数据库为 SQLite，首次启动由 [DatabaseInitializer.cs](../backend/RoomControl.Api/Data/DatabaseInitializer.cs) 一次性创建表结构。接口层不暴露数据库差异。
- 定时任务与手动任务只接受数字控制点；模拟和串口映射可通过类型化控制点 API 配置、读取状态及发送值。
