# RoomControl

**教室 / 会议室集中控制平台** — 面向单站点内网部署的中控管理系统。

RoomControl 包含教室与 CIP 控制点管理、状态快照、网页指令、实时状态推送、定时任务与手动任务、操作日志，并可接入任意兼容 RTSP 的网络摄像头，通过 MediaMTX 转为 WebRTC 在操作台预览画面、录制录像并管理回收站。

平台采用 **.NET 10 + ASP.NET Core + EF Core + Quartz.NET + 原生 WebSocket** 构建后端，**Vue 3 + TypeScript + Vite** 构建前端。核心业务与录像媒体数据分别使用独立的 **SQLite (WAL)** 文件；单站点部署无需单独安装数据库服务。另提供仅适用于 Windows 的 **.NET 10 WPF 托盘管理器**。

第一阶段微服务边界已包含独立的实时状态宿主与定时任务宿主：

- `RoomControl.Realtime.Host` 接管实时事件分发；Remote 模式下 API 将同源 `/ws/control` 转发至实时宿主。两个进程需使用相同的核心数据库、Data Protection 密钥目录和会话绝对寿命配置；`RealtimeHost:Endpoint` 的 HTTP 地址仅允许回环地址，跨主机需使用 HTTPS。可通过 `RealtimeHost:Mode=InProcess|Remote` 回退。
- `RoomControl.Scheduler.Host` 接管 Quartz 调度与定时控制执行，可通过 `SchedulerHost:Mode=InProcess|Remote` 回退。Remote 模式下，任务变更会通知调度宿主立即对账；通知失败会记录警告，由宿主每 30 秒重试。如果一次性任务在对账前已到期，将记录为错过，不会自动补发。

设置页的服务状态会展示这两个宿主的运行状态；暂不支持从页面启停它们。

---

## 系统架构

| 层 | 技术栈 | 职责 |
|---|---|---|
| API / 后台服务 | .NET 10、ASP.NET Core (Minimal API)、EF Core、Quartz.NET、原生 WebSocket | REST 接口、定时任务调度、实时状态推送、配置与权限管理 |
| 网页控制台 | Vue 3、TypeScript、Vite | 单页应用，包含系统总览、教室操作、系统配置、视频录像与操作记录五个工作区 |
| 托盘管理器 | .NET 10 WPF | 通知区域常驻，启停平台、维护端口与本机设置 |
| 媒体服务 | .NET 10（`RoomControl.Media.Host`） | 独立进程承载媒体数据库写入与录像文件读写，默认启用 |
| 数据库 | SQLite (WAL 模式) | 核心业务库与媒体库独立存储，无需单独安装数据库服务 |

### 状态链路

```
CIP 中控 → 设备网关 (RoomControl.Gateway) → 后端状态存储 → REST 快照 / WebSocket 增量推送 → 网页
```

- CIP 网关默认由独立的 `RoomControl.Gateway.Host` 进程承载，通过版本化事件游标和状态快照与 API 跨进程通信，不访问 API 数据库；设置 `ControllerGateway:Mode=InProcess` 可回退到 API 进程内。
- 媒体数据库写入与录像文件读写默认由独立的 `RoomControl.Media.Host` 进程承担，API 通过带 HMAC 签名认证的内部接口访问；设置 `MediaHost:Mode=InProcess` 可回退到 API 进程内。
- 每次推送带 `epoch` 与每个教室单调递增的 `version`；客户端发现版本跳号时用 `GET /api/rooms/{roomId}/state` 补齐，服务端重启导致 `epoch` 变化时用 `GET /api/rooms` 整体校准。
- 中控断开后状态会标记离线，界面保留最近一次状态及时间。

### 安全与可观测性

- **认证**：HttpOnly + `SameSite=Strict` Cookie 会话，8 小时滑动过期并受默认 24 小时的绝对会话寿命限制（`Authentication:AbsoluteSessionLifetimeHours`，1–168 小时），PBKDF2-SHA256（210,000 次迭代）存储密码。
- **角色**：`admin`（管理员）、`operator`（操作员）、`viewer`（观看员），细粒度权限控制。
- **限流**：登录按 IP 限流，账号连续失败 5 次锁定 5 分钟。
- **日志**：Serilog 结构化日志，请求关联 ID，管理端 `GET /api/diagnostics`，`/health/live`、`/health/ready` 探针。
- **备份**：核心库与媒体库分别用 SQLite `VACUUM INTO` 每日 2 点快照，默认各保留 14 份；录像视频目录和 Data Protection 密钥需另行备份。

---

## 快速开始

### 本机开发（Windows）

**前提条件**：.NET 10 SDK、Node.js 20.19+

1. 将仓库根目录的 `.env.example` 复制为 `.env`，并将管理员密码替换为至少 12 个字符的本地强密码。
2. 安装 VS Code 的 C# Dev Kit 扩展，并在仓库根目录打开工作区。
3. 首次调试前，在仓库根目录执行 `.\scripts\Get-MediaMtx.ps1 -DestinationDirectory .\backend\RoomControl.Api` 下载 MediaMTX。
4. 首次运行需初始化开发数据库（同时创建核心库与媒体库）：

   ```powershell
   dotnet run --project backend\RoomControl.Api -- --init-database
   ```

5. 打开“运行和调试”，选择 **RoomControl Backend (LAN)**（仅后端）或 **RoomControl Full Stack (LAN)**（含前端）；首次运行前端需先在 `web` 目录执行 `npm ci`。

调试时媒体服务（`RoomControl.Media.Host`，默认 `5092`）与 CIP 网关（`RoomControl.Gateway.Host`，默认 `5091`）作为独立进程启动，可分别设置断点；Development 配置中的回环地址与固定开发密钥已与各宿主启动配置匹配。API 默认监听 `http://localhost:5000`；前端 Vite 监听 `0.0.0.0:5173` 并代理 API、健康检查与实时通道请求到本机。API 会同步启动和停止 MediaMTX。

#### 命令行启动

```powershell
# 0. 首次运行：初始化核心库与媒体库（管理员账号来自仓库根目录 .env）
dotnet run --project backend\RoomControl.Api -- --init-database

# 1. 启动独立媒体服务（单独终端）
dotnet run --project backend\RoomControl.Media.Host

# 2. 启动独立 CIP 网关（单独终端）
dotnet run --project backend\RoomControl.Gateway.Host

# 3. 启动 API（单独终端）
dotnet run --project backend\RoomControl.Api --urls http://localhost:5000

# 4. 启动网页（单独终端）
Set-Location web
npm install
npm run dev
```

登录后进入**配置**页：先添加楼栋与楼层，再添加教室，随后选择中控类型并填写 CIP 模拟器地址、端口与 IPID，最后添加数字控制点。

启动兼容 CIP Raw 的模拟器并配置 IP 表后，在 RoomControl 中填写模拟器的主机地址、端口和 IPID。

### Windows 一键部署（SQLite）

以管理员身份打开 PowerShell，在项目根目录运行：

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\install.ps1 -AllowInsecureHttp
```

- 按提示选择安装盘符，首次安装时设置管理员用户名和至少 12 位密码。
- 默认程序、数据和录像分别位于所选盘符的 `RoomControl\Program`、`RoomControl\Data` 和 `RoomControl\Recordings`。
- 媒体读写与 CIP 网关默认分别由独立进程（`mediahost`、`gateway` 子目录）承担，API 与独立服务通过回环内部接口、随机共享密钥和 HMAC 签名通信；需要回退到 API 进程内时传入 `-MediaMode InProcess` / `-GatewayMode InProcess`。
- 安装器默认启用独立实时和调度宿主；`-GatewayMode InProcess` 时调度也回退到 API 进程内，避免重复执行。已有 Windows 服务切换网关模式或缺少新宿主服务时，请使用 `-InstallAsService` 升级。
- 安装完成后**不会自动启动 API**，也不会自动打开浏览器。从开始菜单启动 `RoomControl 管理器`（托盘程序）即可启动平台。

如需由 Windows 服务托管 API（随系统自动启动、崩溃自动重启）：

```powershell
.\install.ps1 -InstallAsService -AllowInsecureHttp -TimeZoneId "China Standard Time"
```

更多部署参数与 HTTPS 反向代理配置见 [部署指南](./docs/deployment.md)。

### 打包发布（离线部署包）

在打包机（需 .NET 10 SDK 和 Node.js）运行：

```powershell
.\publish.ps1
```

输出：

- `artifacts\RoomControl-<版本>-win-x64\`：可直接复制的发布目录
- `artifacts\RoomControl-<版本>-win-x64.zip`：发布压缩包

目标机只需预装 **.NET 10 ASP.NET Core 运行时**和 .NET 10 桌面运行时，无需 SDK 或 Node.js。以管理员身份运行压缩包内的 `Install-RoomControl.ps1` 即可安装。

---

## 项目结构

```
RoomControl/
├── README.md                      # 项目总览、快速开始、部署指南
├── .env.example                   # 本地开发环境变量模板
├── install.ps1                    # Windows 一键安装脚本
├── publish.ps1                    # 离线发布打包脚本
├── backend/                       # 后端 (.NET 10)
│   ├── RoomControl.Api/           # ASP.NET Core API 项目
│   │   ├── Contracts/             # API 请求/响应契约
│   │   ├── Data/                  # EF Core 上下文、版本迁移与数据库初始化
│   │   ├── Endpoints/             # Minimal API 端点定义
│   │   ├── Integrations/          # 中控适配器 (Crestron CIP 等)
│   │   ├── Models/                # 实体模型
│   │   ├── Realtime/              # 纯 WebSocket 实时通道 (/ws/control)
│   │   ├── Services/              # 业务服务 (用户、定时任务、日志等)
│   │   ├── Startup/               # 启动引导与管道配置
│   │   └── Program.cs             # 应用入口
│   ├── RoomControl.Gateway/       # CIP 协议适配与网关抽象
│   ├── RoomControl.Gateway.Host/  # 独立 CIP 网关服务进程（默认启用）
│   ├── RoomControl.Media.Host/    # 独立媒体服务进程（默认启用）
│   └── RoomControl.Tray/          # WPF 托盘管理器
├── web/                           # 前端 (Vue 3 + TypeScript + Vite)
│   ├── src/
│   │   ├── api-types.ts           # 由 OpenAPI 契约自动生成
│   │   ├── components/            # Vue 组件
│   │   │   └── pages/             # 登录、总览、操作、配置、录像和日志页面
│   │   ├── lib/                   # 状态管理与工具函数
│   │   └── styles/                # 设计系统令牌与样式
│   └── package.json
├── docs/                          # 技术文档与用户指南
│   ├── README.md                  # 文档索引
│   ├── getting-started.md         # 开发环境搭建
│   ├── deployment.md              # 生产部署与配置
│   ├── architecture.md            # 系统架构与设计决策
│   ├── security.md                # 安全模型与最佳实践
│   ├── api.md                     # REST 与 WebSocket 实时接口参考
│   ├── realtime-protocol.md       # 实时通道协议（纯 WebSocket）
│   ├── database.md                # 数据库表结构与迁移
│   ├── tray.md                    # 托盘管理器使用指南
│   ├── user-guide.md              # 最终用户操作说明
│   ├── controller-protocols/      # 中控协议说明
│   └── openapi/                   # OpenAPI 契约 (自动生成)
└── .github/workflows/ci.yml       # 持续集成流水线
```

---

## 文档导航

| 文档 | 说明 | 适用对象 |
|---|---|---|
| [docs/getting-started.md](./docs/getting-started.md) | 本地开发环境搭建与首次运行 | 开发者 |
| [docs/deployment.md](./docs/deployment.md) | Windows 一键部署、离线包、服务模式、反向代理 | 运维人员 |
| [docs/architecture.md](./docs/architecture.md) | 系统架构、状态链路、实时一致性 | 架构师 / 开发者 |
| [docs/security.md](./docs/security.md) | 认证、授权、限流、数据保护、安全配置 | 安全管理员 |
| [docs/api.md](./docs/api.md) | REST 端点、实时事件、数据模型、错误码 | 开发者 / 集成方 |
| [docs/realtime-protocol.md](./docs/realtime-protocol.md) | 纯 WebSocket 实时通道协议、心跳与重连约定 | 开发者 / 集成方 |
| [docs/database.md](./docs/database.md) | 表结构、索引、删除行为、数据库初始化 | 数据库管理员 |
| [docs/tray.md](./docs/tray.md) | 托盘管理器安装、设置、故障排查 | 现场运维 |
| [docs/user-guide.md](./docs/user-guide.md) | 登录、教室操作、系统配置、视频录像、操作记录 | 最终用户 |
| [docs/controller-protocols/](./docs/controller-protocols/) | 中控协议说明 (CIP Raw 等) | 集成开发者 |

---

## 验证

```powershell
dotnet test backend\RoomControl.Tests\RoomControl.Tests.csproj
dotnet build backend\RoomControl.Gateway.Host\RoomControl.Gateway.Host.csproj -c Release
dotnet build backend\RoomControl.Tray\RoomControl.Tray.csproj -c Release
Set-Location web
npm run lint
npm test
npm run build
```

`npm run build` 会先执行 `vue-tsc` 类型检查再打包前端；`npm test` 运行 Vitest 单元测试，交互改动仍需按工作区手动回归。

---

## 许可证

见 [License](./License)。代码由 AI 辅助编写，生产环境使用前请进行充分的安全审查与功能验证。