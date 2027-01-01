# 快速开始（开发环境）

本文档说明如何在 Windows 上搭建 RoomControl 本地开发环境，首次运行前后端，并进行调试。

---

## 前提条件

| 工具 | 版本 | 说明 |
|---|---|---|
| .NET 10 SDK | 10.0.x | 后端编译与运行 |
| Node.js | 20.19+ | 前端构建与开发服务器 |
| Visual Studio Code | 最新版 | 推荐 IDE，安装 C# Dev Kit 扩展 |
| Git | 最新版 | 版本控制 |

---

## 1. 获取源码

```powershell
git clone https://github.com/zhuld/RoomControl.git
cd RoomControl
```

---

## 2. 配置环境变量

将仓库根目录的 `.env.example` 复制为 `.env`，并按需修改：

```powershell
Copy-Item .env.example .env
```

`.env` 内容示例：

```
# 本机开发环境变量：复制为 .env 后按需修改，.env 不会提交到仓库。
Authentication__AdminUser=admin
Authentication__AdminPassword=请替换为至少12位的本地强密码
VITE_API_PROXY_TARGET=http://localhost:5000

# 可选：反向代理改写了 Host 时，补充浏览器实际访问的来源
# Security__AllowedOrigins__0=https://room.example.com

# 可选：站点时区；留空表示服务器本地时区
# Site__TimeZoneId=Asia/Shanghai

# 可选：API 滚动日志目录
# Diagnostics__LogDirectory=C:\ProgramData\RoomControl\logs

# 可选：Cookie 与摄像头密码的加密密钥目录
# DataProtection__KeysPath=C:\ProgramData\RoomControl\keys

# 平台只使用 SQLite；默认连接串见 appsettings.Development.json。
# ConnectionStrings__RoomControl=Data Source=C:\ProgramData\RoomControl\roomcontrol.db
```

> `.env` 已加入 `.gitignore`，不会提交到仓库。API 在 Development 环境会自动读取仓库根目录的 `.env`（已存在的环境变量优先）。
> Vite 开发服务器也从该文件读取 `VITE_API_PROXY_TARGET`，用于将 API、健康检查和实时通道请求代理到后端。

---

## 3. 启动后端（API、独立媒体服务、独立 CIP 网关）

开发环境同样使用独立进程：API 默认通过 `http://127.0.0.1:5092` 调用 `RoomControl.Media.Host`、通过 `http://127.0.0.1:5091` 调用 `RoomControl.Gateway.Host`。开发配置 [appsettings.Development.json](../backend/RoomControl.Api/appsettings.Development.json) 与两个宿主项目的 `Properties\launchSettings.json` 已包含匹配的回环地址和固定开发密钥（仅 Development 使用）。

### 使用 VS Code

1. 安装 VS Code 的 **C# Dev Kit** 扩展。
2. 在仓库根目录打开工作区。
3. 首次调试前，在仓库根目录执行 `.\scripts\Get-MediaMtx.ps1 -DestinationDirectory .\backend\RoomControl.Api`，下载并校验 Windows x64 版 MediaMTX。
4. 首次运行需初始化开发数据库（创建核心库 `roomcontrol.db` 与媒体库 `roomcontrol.media.db`，管理员账号来自 `.env`）：

   ```powershell
   dotnet run --project backend\RoomControl.Api -- --init-database
   ```

5. 打开“运行和调试”，选择 **RoomControl Backend (LAN)**（API + 媒体服务 + CIP 网关）或 **RoomControl Full Stack (LAN)**（再加前端）。三个后端进程各自有独立调试会话，可分别在 API、媒体服务和网关中断点。
6. 首次运行前端前，需先在 `web` 目录执行 `npm ci`。

API 默认监听 `http://localhost:5000`，使用 Development 配置（默认 SQLite），数据库文件位于 `backend\RoomControl.Api` 目录。媒体服务默认监听 `5092`，并按与 API 相同的 `ConnectionStrings:RoomControl` 自动推导同目录下的 `roomcontrol.media.db`；CIP 网关默认监听 `5091`。
API 调试启动时会自动启动项目目录中的 MediaMTX，正常停止 API 时会同步停止。下载的文件不纳入 Git；可在 `backend\RoomControl.Api\mediamtx\mediamtx.yml` 调整本机设置。

> 若只单独调试 API 而不启动媒体服务或网关，API 仍可启动，但对应模块会显示不可用（录像/中控操作不可用）；请在启动复合配置或单独启动两个宿主项目后使用。

### 使用命令行

```powershell
# 1. 首次运行：初始化核心库与媒体库（管理员账号来自仓库根目录 .env）
dotnet run --project backend\RoomControl.Api -- --init-database

# 2. 启动独立媒体服务（单独终端）
dotnet run --project backend\RoomControl.Media.Host

# 3. 启动独立 CIP 网关（单独终端）
dotnet run --project backend\RoomControl.Gateway.Host

# 4. 启动 API（单独终端）
dotnet run --project backend\RoomControl.Api --urls http://localhost:5000
```

各宿主项目的默认启动配置（`launchSettings.json`）会自动注入监听地址与共享密钥，两个宿主都会读取仓库根目录 `.env`；媒体库路径默认由 `ConnectionStrings:RoomControl` 推导，也可通过 `.env` 中的 `ConnectionStrings__Media` 显式指定（API 与媒体服务保持一致）。如需使用 `InProcess` 调试，可将 `appsettings.Development.json` 中对应 `Mode` 改为 `InProcess` 并避免启动对应宿主进程。也可以约定新的开发密钥覆盖（API 与宿主两边必须一致）：
`MediaHost__SharedKey` / `ControllerGateway__SharedKey`、宿主侧 `MediaHost__SharedKey` / `Gateway__SharedKey`。

后端各项目的版本号由 [backend/Directory.Build.props](../backend/Directory.Build.props) 按 Git 提交数自动生成（形如 `1.7.253`），无需逐个修改 csproj；提交后版本自动递增，调整主/次版本时修改其中的 `VersionPrefix`，没有 Git 信息时回退为 `1.7.0`。未提交改动不会改变版本号，同一提交的重复构建结果保持一致。前端 [vite.config.ts](../web/vite.config.ts) 按同一规则生成版本号（读取相同的 `VersionPrefix` 与 Git 提交数），因此状态页展示的各模块版本号一致。

---

## 4. 启动前端（Web）

```powershell
Set-Location web
npm ci
npm run dev
```

Vite 开发服务器默认监听 `0.0.0.0:5173`，并将 `/api`、`/health` 与 `/ws`（含 WebSocket 升级）代理到本机 `http://localhost:5000`。打开 Vite 输出的本机地址即可访问控制台。

---

## 5. 首次登录与配置

1. 在浏览器打开 `http://localhost:5000`（或 Vite 开发服务器地址）。
2. 使用 `.env` 中设置的管理员账号和密码登录。
3. 进入**配置**页，按以下顺序完成接入：
   - **站点设置**：配置站点名称、副标题、Logo 和日志保留天数，并可备份或恢复站点配置。录像目录在 Tray 程序的设置中配置。
   - **楼栋与楼层**：添加楼栋（可选自动创建楼层）或单独添加楼层。
   - **教室管理**：选择已配置的楼栋与楼层，添加教室。
   - **教室设备**：为教室接入中控（首期支持 Crestron CIP Raw）与 RTSP 摄像头（MediaMTX 随 RoomControl 一同部署）。
   - **定时任务**：创建一次性或按周重复的自动任务。
   - **手动任务**：创建聚合多间教室同名控制点的手动触发任务。
   - **用户与权限**：创建操作员/观看员账号。

> 启动兼容 CIP Raw 的模拟器并配置 IP 表后，在 RoomControl 中填写模拟器的主机地址、端口和 IPID。默认 CIP Raw 端口为 `41794`。

---

## 6. 远程调试（让其他电脑访问开发环境）

需要在另一台电脑上打开页面，断点仍在本机 VS Code 中生效时：

1. 在管理员 PowerShell 中放行开发端口：

```powershell
New-NetFirewallRule -DisplayName "RoomControl Dev Web 5173" -Direction Inbound `
  -Protocol TCP -LocalPort 5173 -Action Allow -Profile Domain,Private -RemoteAddress LocalSubnet
New-NetFirewallRule -DisplayName "RoomControl Dev API 5000" -Direction Inbound `
  -Protocol TCP -LocalPort 5000 -Action Allow -Profile Domain,Private -RemoteAddress LocalSubnet
```

2. 在“运行和调试”中选择 **RoomControl Full Stack (LAN)**：API 改为监听 `http://0.0.0.0:5000`，并同时启动监听本机 `5091`/`5092` 的独立网关与媒体服务；前端以 `npm run dev:host` 监听 `0.0.0.0:5173`。
3. 查看 Vite 输出的 `Network:` 地址，在另一台电脑打开 `http://<开发机IP>:5173`。
4. 页面请求由 Vite 代理转发到本机 `http://localhost:5000`，代理已开启 `xfwd`，登录限流和操作日志仍按真实客户端 IP 统计。

> 仅限同一可信内网使用；不要把开发端口暴露到公网。

---

## 7. 验证

```powershell
# 后端测试
dotnet test backend\RoomControl.Tests\RoomControl.Tests.csproj

# 托盘管理器构建
dotnet build backend\RoomControl.Tray\RoomControl.Tray.csproj -c Release

# 前端构建（含类型检查）
Set-Location web
npm run build
```

前端单元测试使用 Vitest，可在 `web` 目录运行 `npm test`；交互改动仍需按工作区手动回归。

---

## 常见问题

| 问题 | 可能原因 | 解决办法 |
|---|---|---|
| `dotnet run` 报错端口被占用 | 5000/5091/5092 端口已被其他进程占用 | 结束占用进程，或调整对应监听地址/端口 |
| 状态页显示媒体服务或 CIP 网关不可用 | 对应宿主项目未启动或密钥/地址不一致 | 使用 **RoomControl Backend (LAN)** 复合配置，或单独运行两个宿主项目；确认 Development 密钥一致 |
| 独立媒体服务启动失败提示媒体数据库尚未迁移 | 尚未执行首次数据库初始化 | 运行 `dotnet run --project backend\RoomControl.Api -- --init-database`（会同时创建媒体库） |
| MediaMTX 文件不存在或启动失败 | 未下载、配置无效或端口被占用 | 运行上述下载命令，检查 API 日志及 9997、8889、8189 等端口 |
| 前端无法连接 API | Vite 代理未正确配置或 API 未启动 | 确认 API 正在运行，前端 `npm run dev` 已启动 |
| 数据库初始化失败 | 数据库文件被锁定或权限不足 | 关闭占用数据库的进程，确保对数据目录有写入权限 |
| 登录后页面空白 | 前端未构建或 API 未响应 | 检查浏览器控制台错误，确认 API 进程运行正常 |
