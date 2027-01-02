# 系统架构

本文档深入说明 RoomControl 的系统架构、状态链路、实时一致性机制、数据库设计原则及关键设计决策。

---

## 1. 整体架构

RoomControl 面向单站点内网部署：核心业务保留在单个 API 进程中，媒体读写与 CIP 设备连接默认分别由独立的 `RoomControl.Media.Host` 与 `RoomControl.Gateway.Host` 进程承载（也支持配置 `InProcess` 回退）。跨平台 ASP.NET Core API 与独立服务可运行于 Windows 或 Linux；WPF 托盘管理器仅支持 Windows。

```
┌─────────────────────────────────────────────────────────────┐
│                   网页控制台 (Vue 3 + TypeScript)            │
│ 系统总览 / 教室操作 / 系统配置（9 步）/ 视频录像 / 操作记录      │
└──────────────────────┬──────────────────────────────────────┘
                       │ HTTP / WebSocket (/ws/control)
┌──────────────────────▼──────────────────────────────────────┐
│              ASP.NET Core API (.NET 10, Minimal API)         │
│  ┌─────────────┐ ┌─────────────────┐ ┌───────────────────┐ │
│  │ REST 端点   │ │ 实时 WebSocket   │ │ 中控连接协调器      │ │
│  │ /api/*      │ │ /ws/control     │ │ IControllerGateway│ │
│  └─────────────┘ └─────────────────┘ └──────────┬────────┘ │
│  ┌───────────────────────────────────────────────────────┐ │
│  │  Quartz.NET 定时任务调度                                 │ │
│  └───────────────────────────────────────────────────────┘ │
│  ┌─────────────────────────┐ ┌──────────────────────────┐ │
│  │ 核心 EF Core + SQLite   │ │ 媒体接口（默认独立进程）   │ │
│  │ 用户、配置、任务、审计  │ │ 媒体 EF Core + SQLite     │ │
│  └─────────────────────────┘ └──────────────────────────┘ │
└──────────────────────┬──────────────────────────────────────┘
                       │ 内部 HTTP + HMAC 签名（默认独立进程）
┌──────────────────────▼──────────────────────────────────────┐
│          RoomControl.Gateway.Host（默认独立进程）              │
│     CIP 长连接、重连、命令转发、版本化事件游标与状态快照        │
└──────────────────────┬──────────────────────────────────────┘
                       │ TCP (CIP Raw)
┌──────────────────────▼──────────────────────────────────────┐
│              中控设备 (Crestron CIP / 模拟器)                  │
└─────────────────────────────────────────────────────────────┘
```

### 技术栈

| 层 | 技术 | 职责 |
|---|---|---|
| API / 后台 | .NET 10、ASP.NET Core、EF Core、Quartz.NET、原生 WebSocket、Serilog | REST 接口、定时调度、实时推送、结构化日志 |
| CIP 网关 | .NET 10 Worker / ASP.NET Core Minimal API（`RoomControl.Gateway.Host`） | 默认独立进程持有 CIP 设备连接；API 仍负责数据库和业务状态 |
| 媒体服务 | .NET 10 ASP.NET Core Minimal API（`RoomControl.Media.Host`） | 默认独立进程持有媒体数据库写入与录像文件读写；API 通过带 HMAC 签名的内部 HTTP 接口访问 |
| 前端 | Vue 3、TypeScript、Vite | 单页应用，包含系统总览、教室操作、系统配置、视频录像与操作记录五个工作区 |
| 托盘管理器 | .NET 10 WPF（仅 Windows） | 通知区域常驻，启停平台、维护本机设置 |
| 数据库 | SQLite (WAL 模式) | 核心库与媒体库独立文件，无需单独安装数据库服务 |

---

## 2. 状态链路

```
CIP 中控 → 设备网关 (RoomControl.Gateway) → 后端状态存储 → REST 快照 / WebSocket 增量推送 → 网页
```

### 各环节说明

1. **中控设备**：通过 TCP CIP Raw 协议上报 Join 状态，接收脉冲指令。
2. **设备网关**：实现 `IControllerGateway` 接口，负责连接建立、注册、心跳、Join 指令发送、状态解析。默认由 `RoomControl.Gateway.Host` 独立进程承载，设置 `ControllerGateway:Mode=InProcess` 可回退到 API 进程内；数据库仍只由 API 访问。
   - API 与网关使用带 HMAC 签名的内部 HTTP API：共享密钥仅用于计算 `X-RoomControl-Signature` 请求与响应签名，不在请求头或明文通道中传输；请求带时间戳、随机数与防止重放的校验。非 TLS HTTP 只允许 loopback。跨主机通信必须配置 HTTPS。
   - Join、连接、流量和活动事件携带单调序号，客户端断线后从事件游标续读；事件窗口溢出或 API 重启时下发当前连接/状态快照，并请求在线设备重新回放状态。
   - 控制命令无自动重试；调用超时会返回结果未知的 `503`，调用方应根据设备实际状态核验，避免重复脉冲。
3. **后端状态存储**：`JoinSnapshots` 表保存每个 (控制器, 信号类型, Join 编号) 的最近一次值；`Controllers` 表保存中控在线状态。
4. **REST 快照**：`GET /api/rooms` 返回完整教室状态树；`GET /api/rooms/{roomId}/state` 返回单房间快照，用于版本跳号补齐。
5. **WebSocket 增量推送**：纯 WebSocket 通道 `/ws/control`（协议见 [realtime-protocol.md](./realtime-protocol.md)）推送 `joinStateChanged`、`joinValueChanged`、`controllerStatusChanged`、`controllerTraffic` 事件，仅推送变化，不补发断线期间事件。业务层通过 `IRealtimeNotifier` 推送，不直接依赖传输实现。
6. **网页**：客户端通过 WebSocket 订阅教室并接收增量推送，版本跳号时调用快照接口补齐。

---

## 3. 实时一致性

### Epoch 与 Version 机制

- 每次推送携带 `epoch`（服务端进程的状态流标识，重启后变化）与 `version`（每个教室单调递增的事件版本号）。
- 客户端发现 `version` 跳号时，调用 `GET /api/rooms/{roomId}/state` 补齐单个教室。
- 服务端重启导致 `epoch` 变化时，客户端调用 `GET /api/rooms` 整体校准。

### 客户端校准时机

- 首次订阅教室
- 重新订阅教室
- 自动重连成功后
- 页面从后台恢复到前台
- 自动重连持续失败时仍按退避重试，避免界面长期停留在旧状态

### 状态语义

- 控制点状态以中控上报为准，**不将“指令已写入 TCP”视为设备状态已变更**。
- 从未上报或服务启动后尚未收到回报时，按低电平（关闭）处理，不出现“未知”状态。
- 服务重启时将全部快照重置为低电平，等待设备重新上报。

---

## 4. 数据库设计

### 存储选型

- **SQLite (WAL 模式)**：核心业务和媒体分别拥有数据库文件，无需单独安装数据库服务，适合单站点内网。媒体库默认由独立 `RoomControl.Media.Host` 进程独占写入与读写录像文件；仅在显式设置 `MediaHost:Mode=InProcess` 时随 API 进程运行。
- **数据库初始化**：首次启动通过 EF Core `EnsureCreated` 创建结构；已知录像回收站及归属旧结构在一致性备份后事务升级，其他结构不匹配时明确报错。媒体库在安装或首次启动时创建，独立媒体服务启动前要求媒体库已带迁移标记。

### 核心数据库表

| 表 | 职责 |
|---|---|
| `Buildings` | 楼栋选项 |
| `Floors` | 楼层选项（归属楼栋） |
| `Rooms` | 教室（保留旧版单摄像头兼容字段） |
| `RoomCameras` | 教室接入的网络摄像头（一个教室可配置多路） |
| `Controllers` | 中控设备与连接配置 |
| `JoinMappings` | 控制点（Join 映射） |
| `JoinSnapshots` | 设备最近一次上报的 Join 值 |
| `Schedules` | 定时任务执行目标 |
| `ScheduleExecutions` | 定时任务执行记录 |
| `ManualTasks` | 手动任务定义 |
| `ManualTaskTargets` | 手动任务覆盖的教室与控制点 |
| `ManualTaskExecutions` | 手动任务执行摘要 |
| `SiteSettings` | 站点品牌与日志保留天数（单行表） |
| `Users` | 登录账号 |
| `LoginAttempts` | 登录失败计数与锁定 |
| `AuditLogs` | 操作日志（追加写） |
| `CameraRecordings`、`CameraRecordingSegments`、`TrashedRecordingSegments` | 迁移兼容表；已迁移站点只读保留，作为回滚来源 |

新录像和媒体元数据的唯一运行时写入者为媒体数据存储，默认文件为核心数据库同目录的 `roomcontrol.media.db`，也可通过 `ConnectionStrings:Media` 独立指定。媒体库包含录像、分段、回收站、回收站设置和迁移标记；`RoomId` 是跨库关联标识，不建立核心库外键或跨库事务。

录像和回收站下载通过媒体接口提供内容流，API 不再依赖媒体文件的本机路径；预览索引仍由媒体侧生成。媒体接口默认由独立 `RoomControl.Media.Host` 进程承载：API 通过 `/internal/media/v1/*` 调用命令、Range 文件转发、媒体库 `VACUUM INTO` 备份与状态探测；媒体服务反向通过 API 的 `/internal/media/v1/rooms` 获取教室与摄像头凭据。两侧使用至少 32 字节共享密钥计算 HMAC-SHA256 请求与响应签名（`X-RoomControl-Signature` / `X-RoomControl-Response-Signature`），共享密钥本身不传输；请求带时间戳、随机数和正文哈希，服务端校验响应签名并拒绝重放。HTTP 时仅允许 loopback，跨主机必须使用 HTTPS。媒体服务停止或不可达时，`GET /api/system/status` 将媒体模块标记为不可用，其余功能继续工作。

### 关系与删除行为

```
Buildings 1 ──* Floors            (Cascade)
Rooms     1 ──0..1 Controllers    (Cascade)
Controllers 1 ──* JoinMappings    (Cascade)
Controllers 1 ──* JoinSnapshots   (无外键，接口显式清理)
JoinMappings 1 ──* Schedules               (SetNull)
Schedules    1 ──* ScheduleExecutions      (Restrict，接口先删记录)
ManualTasks  1 ──* ManualTaskTargets       (Cascade)
ManualTasks  1 ──* ManualTaskExecutions    (Cascade)
JoinMappings 1 ──* ManualTaskTargets       (SetNull)
```

### 通用约定

- **时间存储**：SQLite 不支持 `DateTimeOffset`，统一通过 ValueConverter 存为 UTC ticks（INTEGER）。
- **名称快照**：`Rooms.Building/Floor`、`Schedules.RoomName/JoinName`、`ManualTaskTargets.RoomName/JoinName` 为冗余快照，保证删除后历史记录仍可读。
- **运行态数据**：`Controllers.IsOnline/LastError` 与 `JoinSnapshots` 在进程启动时重置，不属于持久业务数据。
- **单行表**：`SiteSettings` 只存在固定 ID 的一行。
- **媒体所有权**：媒体库中的 `RoomId` 不受核心数据库级联删除；删除教室前由 API 调用媒体服务将录像移入回收站，并保存名称快照。
- **追加写**：`AuditLogs` 与执行记录只插入、不修改，仅由保留策略或所属任务删除时清理。

---

## 5. 安全架构

### 认证与会话

- 登录成功后下发 Cookie `RoomControl.Auth`：`HttpOnly`、`SameSite=Strict`、滑动过期 8 小时，并受默认 24 小时的绝对会话寿命限制（`Authentication:AbsoluteSessionLifetimeHours`，1–168 小时）；HTTPS 下附带 `Secure`。
- 每次请求重新校验账号是否存在且启用；密码修改或重置会轮换安全戳，旧 Cookie 立即失效。
- 密码使用 PBKDF2-SHA256（210,000 次迭代、每账号独立随机盐）存储；固定时间比较避免时序攻击。

### 授权

| 角色 | 权限范围 |
|---|---|
| `admin` | 全部配置、用户管理、操作日志、控制指令、定时任务 |
| `operator` | 查看状态、查看操作日志、发送控制指令、定时任务全管理 |
| `viewer` | 只读：查看教室、控制点状态与中控在线情况 |

### 防护措施

- 登录按 IP 限流（20 次/分钟），录像片段使用独立令牌桶限流，其他 API 按 IP 限流（300 次/分钟）。
- 账号连续失败 5 次锁定 5 分钟，失败记录持久化。
- 生产环境默认拒绝非 HTTPS（回环除外）；CSP、HSTS、`X-Content-Type-Options`、`X-Frame-Options` 等响应头。
- 对 `/api` 与 `/ws` 请求校验 `Origin` 作为 CSRF 防护。
- 摄像头密码使用 Data Protection 加密落库，密钥环需与数据库一起备份。

---

## 6. 可观测性

### 健康检查

| 探针 | 路径 | 说明 |
|---|---|---|
| 存活 | `/health/live` | 进程存活，不访问数据库 |
| 就绪 | `/health/ready` | 数据库连通性 + 磁盘空间 |
| 兼容 | `/health` | 等同 `/health/ready` |

### 诊断

- `GET /api/diagnostics`：在线中控数、脉冲计数、迁移状态、磁盘空间；旧版 `cameras` 计数字段保留兼容。
- `GET /api/system/status`：设置页「服务状态」使用的模块状态与版本汇总（API、数据库、媒体服务、CIP 网关、MediaMTX、中控设备），独立进程模式通过内部状态端点探测。
- `POST /api/system/modules/{moduleId}/control`：模块控制接口，状态页仅使用启动操作；接口仍支持停止与重启。MediaMTX 由 API 进程直接管理；API、媒体服务与 CIP 网关在托盘部署下经命名管道委托 `RoomControl.Tray`，Windows 服务部署下由 API 通过 `sc.exe` 控制对应服务（`RoomControl`、`RoomControl.Media`、`RoomControl.Gateway`）。进程内模式不提供单独控制。
- `System.Diagnostics.Metrics`：`roomcontrol.pulses`、`roomcontrol.join_updates`、`roomcontrol.connection_changes`。
- Serilog 结构化日志：控制台 + `<数据目录>\logs\api-YYYYMMDD.log`，按天/20 MB 滚动，保留 14 天。

### 备份

- 核心数据库和已初始化的媒体数据库各自使用 SQLite `VACUUM INTO` 每日 2 点备份，分别保留 14 份；视频文件目录与 Data Protection 密钥仍需独立纳入运维备份。
- 管理员可调用 `POST /api/backups` 手动触发。

---

## 7. 关键设计决策

| 决策 | 理由 |
|---|---|
| CIP 网关默认独立进程 | 连接生命周期与数据库/身份职责边界清楚，设备连接与重连不阻塞 API；保留 `ControllerGateway:Mode=InProcess` 作为回退 |
| 媒体服务默认独立进程 | 录像文件读写与媒体 SQLite 写入从主 API 进程隔离，避免大文件 IO 阻塞控制与实时推送；保留 `MediaHost:Mode=InProcess` 作为回退 |
| SQLite 而非客户端数据库 | 单站点内网，无需单独安装数据库服务，部署简单 |
| Minimal API 而非控制器 | 轻量、高性能，适合中小型 API 表面 |
| 纯 WebSocket 增量推送而非轮询 | 实时性更好，减少带宽和服务器负载；协议公开且一页文档可描述，不绑定特定厂商客户端 |
| `epoch` + `version` 校准 | 处理服务端重启和客户端缓冲区溢出，保证状态一致性 |
| 名称快照而非外键引用 | 便于配置导入导出，历史数据在楼栋/楼层删除后仍可读 |
| 托盘管理器独立进程 | 现场人员无需命令行即可启停平台，降低运维门槛 |

### 定时任务一致性

- SQLite 中的任务定义是事实来源；Quartz 的任务为运行时投影，不依赖其自身持久化。
- 启动恢复、每次任务定义变更后及运行期间每 30 秒，服务按 SQLite 当前状态对账：补建缺失或定义不匹配的 Quartz Job，并删除已暂停或已删除任务对应的 Job。
- 若 Quartz 同步失败，数据库变更仍保留；后台对账会重试修复。平台继续使用单实例约束，不保证多实例调度。
