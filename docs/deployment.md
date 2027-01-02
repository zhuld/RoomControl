# 生产部署指南

本文档说明 RoomControl 在 Windows 与 Linux 内网环境下的部署方式。Windows 提供自动安装器和托盘管理器；Linux 以无头 ASP.NET Core API 运行，由 systemd 管理。

---

## 部署方式对比

| 方式 | 适用场景 | 目标机前提 |
|---|---|---|
| 源码一键安装（`install.ps1`） | 有开发工具的部署机，直接构建 | .NET 10 SDK、Node.js 20.19+ |
| 离线发布包（`publish.ps1` + `Install-RoomControl.ps1`） | 无法安装开发工具的目标机 | .NET 10 ASP.NET Core 运行时 + 桌面运行时 |
| Linux 无头部署 | Linux 内网服务器，不使用托盘 UI | .NET 10 ASP.NET Core 运行时 |

---

## 方式一：源码一键安装

以管理员身份打开 PowerShell，在项目根目录运行：

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\install.ps1 -AllowInsecureHttp
```

### 常用参数

| 参数 | 说明 | 示例 |
|---|---|---|
| `-Help` | 显示安装脚本的参数说明并退出 | `.\install.ps1 -Help` |
| `-InstallDir` | 自定义程序目录 | `-InstallDir "D:\RoomControl\Program"` |
| `-DataDir` | 自定义数据目录 | `-DataDir "D:\RoomControl\Data"` |
| `-RecordingDir` | 自定义新安装的录像目录 | `-RecordingDir "D:\RoomControl\Recordings"` |
| `-AllowInsecureHttp` | 允许非回环 HTTP（明文传输，仅限可信内网） | `-AllowInsecureHttp` |
| `-InstallAsService` | 将 API 注册为 Windows 服务，随系统启动 | `-InstallAsService` |
| `-ServiceName` | 自定义服务名称 | `-ServiceName "RoomControl"` |
| `-MediaMode` | 媒体服务模式：`Remote`（默认，独立媒体服务进程）或 `InProcess` | `-MediaMode InProcess` |
| `-MediaHostListenUrl` | 独立媒体服务监听地址（仅 `Remote` 模式，HTTP 时须为 loopback） | `-MediaHostListenUrl "http://127.0.0.1:5092"` |
| `-GatewayMode` | CIP 网关模式：`Remote`（默认，独立网关进程）或 `InProcess` | `-GatewayMode InProcess` |
| `-GatewayListenUrl` | 独立 CIP 网关监听地址（仅 `Remote` 模式，HTTP 时须为 loopback） | `-GatewayListenUrl "http://127.0.0.1:5091"` |
| `-ListenUrl` | API 监听地址 | `-ListenUrl "http://127.0.0.1:5000"` |
| `-TimeZoneId` | 站点时区 ID | `-TimeZoneId "China Standard Time"` |
| `-RequireHttps` | 强制 Cookie 始终带 Secure | `-RequireHttps` |
| `-AllowedOrigins` | 允许的跨站来源（反向代理场景） | `-AllowedOrigins "https://room.example.com"` |
| `-KnownProxies` | 信任的代理 IP（用于真实客户端 IP 统计） | `-KnownProxies "10.0.0.10"` |
| `-ServiceAccount` | 服务运行账户（默认低权限 `NT AUTHORITY\LocalService`） | `-ServiceAccount "NT AUTHORITY\LocalService"` |
| `-AllowPrivilegedServiceAccount` | 明确允许高权限 `LocalSystem` | 仅在现场具备风险接受时使用 |
| `-RemoveService` | 卸载 Windows 服务 | `-RemoveService` |

### 安装行为

- 安装时列出可用盘符供选择；假设选择 `X:\`，默认程序目录为 `X:\RoomControl\Program`，SQLite 数据库、日志、备份和密钥环位于 `X:\RoomControl\Data`，新录像位于 `X:\RoomControl\Recordings`。
- `-InstallDir`、`-DataDir` 和 `-RecordingDir` 可分别覆盖默认路径。若同时指定程序和数据目录，则不提示选择盘符；未指定录像目录时使用程序所在盘符的默认录像目录。
- 升级时选择原安装盘符或显式指定原程序和数据目录；旧版默认路径为 `C:\Program Files\RoomControl` 和 `C:\ProgramData\RoomControl`。升级保留原有录像配置，不自动迁移数据或录像。
- 安装时从 `backend\RoomControl.Api\mediamtx` 复制 MediaMTX 文件到安装目录的 `mediamtx` 子目录，不会联网下载；源目录必须包含版本为 1.23.0 的 `mediamtx.exe`、`mediamtx.yml` 和 `LICENSE`。
- 安装完成后**不会自动启动 API**，也不会自动打开浏览器。
- 从开始菜单启动 `RoomControl 管理器`（托盘程序）即可启动平台。
- 在程序目录生成 `appsettings.Production.json`（数据库、Data Protection 密钥、日志、备份路径、站点时区与安全设置）；独立媒体服务与 CIP 网关的生产配置分别写入 `mediahost\appsettings.Production.json` 与 `gateway\appsettings.Production.json`，并生成或沿用 API 与各独立服务之间的随机共享密钥。
- 程序目录与数据目录的 ACL 会删除继承并限制为安装用户、SYSTEM 与本机管理员；服务账户仅获授程序目录读取/执行和数据目录完全控制。普通本机用户无法读取共享密钥或替换程序可执行文件。
- 服务模式安装还会为服务账户追加 `RoomControl`、`RoomControl.Media`、`RoomControl.Gateway` 三个 Windows 服务的查询与启停权限，供模块控制接口使用；权限仅限这三个服务，且不会授予完整服务配置修改权限。设置页仅提供启动按钮。
- 媒体数据库 `<数据目录>\roomcontrol.media.db` 在首次安装（或升级前缺失）时由一次性初始化进程创建并完成旧录像迁移；进入平台运行时后只由媒体服务写入。

### 服务模式

使用 `-InstallAsService` 后，API 由 Windows 服务托管，托盘程序只保留监控与打开管理界面，不再拉起 API，避免与单实例保护冲突。默认还会创建并启动独立媒体服务 `RoomControl.Media`（服务名为 `<ServiceName>.Media`）与独立 CIP 网关 `RoomControl.Gateway`（`<ServiceName>.Gateway`），三者均随系统自动启动且不设置 SCM 依赖关系（依赖会导致 SCM 拒绝停止被依赖的服务），API 启动时容忍独立服务尚未就绪并随后重试；`-RemoveService` 会同时删除三个服务。模块控制接口在服务模式下通过 `sc.exe` 控制这些服务，服务名写入 `appsettings.Production.json` 的 `ModuleControl` 段；设置页仅提供启动操作。升级服务部署时仍需传入 `-InstallAsService`，以刷新服务账户的启停权限并删除旧的 SCM 依赖。

```powershell
.\install.ps1 -InstallAsService -AllowInsecureHttp -TimeZoneId "China Standard Time"
```

### 独立媒体服务（默认启用）

媒体数据库写入与录像文件读写默认由独立的 `RoomControl.Media.Host` 进程承担，避免录像 IO 与 SQLite 写入阻塞主 API 进程。安装和离线发布包会把媒体服务发布到 `<程序目录>\mediahost`，并自动完成以下配置：

- API 的 `appsettings.Production.json` 包含 `MediaHost:Mode=Remote`、`MediaHost:Endpoint` 与 `MediaHost:SharedKey`。
- `mediahost\appsettings.Production.json` 包含 `MediaHost:ListenUrl`（默认 `http://127.0.0.1:5092`）、`MediaHost:CoreEndpoint`（回访 API 的回环地址）、相同的共享密钥、`ConnectionStrings:Media` 以及摄像头和录像根目录设置。
- 内部接口只接受带有效 HMAC-SHA256 签名（`X-RoomControl-Signature`、时间戳、随机数与正文哈希）的请求，并校验响应签名；共享密钥不作为请求头传输，HTTP 时仅允许 loopback 来源。跨主机部署必须使用 HTTPS 并妥善保管共享密钥。
- 服务模式下相关服务使用同一服务账户；程序目录仅授予该账户读取/执行权限，数据目录（含媒体数据库）、默认录像目录与迁移后的录像根目录授予读写权限。

启动/停止脚本与托盘程序在非服务模式下会同时启停独立媒体服务；托盘修改数据目录或录像目录时也会迁移媒体数据库并更新其中的录像路径。Windows 服务部署下不使用托盘启动平台进程，请使用 `Start-RoomControl.ps1`/`Stop-RoomControl.ps1` 或服务管理器控制相关服务。

如需回退到媒体服务随 API 进程内运行（例如排障或无法开放本地端口的环境），安装时传入 `-MediaMode InProcess`，或手工把 API 配置的 `MediaHost:Mode` 改为 `InProcess` 并停止/卸载媒体服务后重启 API。切换前请确认没有录像正在进行；回退到旧版本程序前仍需按「升级与回滚」执行媒体存储回滚。

### 独立 CIP 网关进程（默认启用）

中控设备连接默认由独立的 `RoomControl.Gateway.Host` 进程承载，API 进程不再直接持有 CIP 长连接，避免设备连接、重连与解析阻塞主 API。源码安装和离线发布包会将网关发布到 `<程序目录>\gateway`，并自动完成以下配置：

- API 的 `appsettings.Production.json` 包含 `ControllerGateway:Mode=Remote`、`ControllerGateway:Endpoint` 与 `ControllerGateway:SharedKey`。
- `gateway\appsettings.Production.json` 包含 `Gateway:ListenUrl`（默认 `http://127.0.0.1:5091`）和相同的共享密钥。
- 网关不访问 RoomControl 数据库，API 仍是控制器配置及状态的唯一数据库写入者；内部接口只接受带有效 HMAC-SHA256 签名的请求并校验响应签名，共享密钥不随请求传输，HTTP 时仅允许 loopback。
- 网关默认只监听 `127.0.0.1:5091`，可用 `-GatewayListenUrl` 或 `Gateway__ListenUrl` 覆盖。跨主机部署不能使用 HTTP；必须分别配置 API 与网关的 HTTPS 证书、使用 `https://` 地址并限制防火墙来源。不要把内部网关端口暴露给浏览器或非可信网络。

服务模式下安装器会创建并启动 `<ServiceName>.Gateway` 服务，API 启动时若网关尚未就绪会自动重试连接；托盘与 `Start-RoomControl.ps1`/`Stop-RoomControl.ps1` 在非服务模式下会同时启停独立媒体服务与网关，并把网关日志写入 `<数据目录>\logs\gateway-out.log` / `gateway-error.log`。

网关停止时 API 启动不受影响，页面状态会标记网关不可用；API 不会将指令静默当作成功，控制接口会失败；控制脉冲不会因网络故障自动重试，超时结果应按“未知”处理并核验设备实际状态。启用远程模式前确认服务账号能访问设备网络。

如需回退到网关随 API 进程内运行，安装时传入 `-GatewayMode InProcess`，或手工把 API 配置的 `ControllerGateway:Mode` 改为 `InProcess` 并停止/卸载网关服务后重启 API。手工分步启动时可在网关目录配置 `Gateway__SharedKey`、`Gateway__ListenUrl` 后运行 `dotnet .\gateway\RoomControl.Gateway.Host.dll`，API 侧配置 `ControllerGateway__Mode=Remote`、`ControllerGateway__Endpoint=http://127.0.0.1:5091` 和相同密钥。

### MediaMTX 摄像头中转

摄像头配置使用完整 RTSP URL。RoomControl 不再调用海康 ISAPI，而是通过随发布包提供的 MediaMTX Control API 为每间教室动态注册按需 RTSP 源；网页播放 MediaMTX 提供的 WebRTC 页面。API 启动时启动 MediaMTX，API 正常停止、托盘停止或 Windows 服务停止时也会停止 MediaMTX。

Windows 使用固定版本 MediaMTX v1.23.0（Windows x64），并随包包含其 MIT 许可证。源码安装和发布包构建均从 `backend\RoomControl.Api\mediamtx` 复制本地文件，不会联网下载 MediaMTX。首次部署会把默认配置复制到 `<数据目录>\mediamtx.yml`；升级时保留该文件中的自定义设置。修改后重启 RoomControl 即可应用。默认配置为：

```yaml
api: yes
apiAddress: 127.0.0.1:9997
rtspAddress: 127.0.0.1:8554
authMethod: http
authHTTPAddress: http://127.0.0.1:5000/internal/mediamtx/auth
webrtc: yes
webrtcAddress: 0.0.0.0:8889
webrtcLocalUDPAddress: :8189
moq: no
paths: {}
```

非 Windows 服务部署且由 Tray 启动平台时，手动录像优先使用 Tray 程序「设置 → 录像目录」指定的路径；留空时使用 `RecordingStorage__Root` 或 `Camera__RecordingRoot` 部署配置，仍未配置时保存在核心数据库文件所在目录的 `recordings` 子目录。新安装默认配置为所选盘符的 `RoomControl\Recordings`，Windows 服务同样使用部署配置。修改后需重启平台，仅影响新录像。录像目录不能含 `%`，以免被 MediaMTX 解释为路径模板。已有和正在录制的录像仍保存在原位置，不自动迁移；升级前产生的录像仍使用原先的应用内容目录 `data\recordings`（或原 `Camera__RecordingRoot` 配置），升级后请保留该部署配置与目录。新片段文件名为「楼栋_楼层_教室_时间.mp4」；文件系统不允许的字符会替换为下划线，名称组合超过文件系统长度限制时无法开始录制。旧录像不会自动改名。媒体数据库快照不包含视频文件，需另外备份所有使用过的录像目录；整体备份还应包含 Data Protection 密钥环。

若浏览器无法通过 ICE 自动发现播放主机，在配置文件中添加 `webrtcAdditionalHosts`，填写浏览器可访问的 RoomControl/MediaMTX 主机名或 IP。RoomControl 的默认 Control API 地址为 `http://127.0.0.1:9997`；若地址不同，设置 `Camera__MediaMtxApiUrl`。`Camera__MediaMtxWebRtcUrl` 是服务端访问 MediaMTX WebRTC/WHEP 的基础地址；未配置时固定使用本机 `http://127.0.0.1:8889`，不会使用客户端 `Host` 头。同机部署保持默认即可；MediaMTX 位于其他主机时设置为 API 主机可访问的 MediaMTX 基础地址（例如 `http://192.168.1.10:8889`）。通过 HTTPS 部署时也要为 MediaMTX 配置 HTTPS 播放地址，避免浏览器阻止混合内容。

WebRTC 播放通过同源 WHEP 代理与短时、限定到单间教室的令牌复用当前 RoomControl 会话，浏览器地址与代理日志中不再暴露播放令牌，旧 `/api/rooms/{roomId}/camera/webrtc` 重定向端点已删除。只有管理员和操作员可以播放；同一账号并发 WHEP 会话和令牌数量均有限制。MediaMTX HTTP 鉴权回调仍须保留；同机部署可通过本机 HTTP 回调，若 MediaMTX 位于其他主机，必须将 `authHTTPAddress` 配置为 RoomControl 的 HTTPS 地址，不能通过明文 HTTP 传输播放令牌。若 API 监听端口不是 `5000`，将 `authHTTPAddress` 的端口改为 API 的本机 HTTP 监听端口（远程部署则使用 HTTPS 监听端口）。MediaMTX v1.23.0 已弃用 `authHTTPExclude`，`api`、`metrics`、`pprof` 管理动作也必须通过来源与传输校验后才由 RoomControl 鉴权回调放行，新配置不再需要该参数；旧配置保留它仍可运行但会输出弃用警告。

手动录像使用独立的 MediaMTX 录像路径 `recording-{教室Id}`，通过本机回环 RTSP（`127.0.0.1:8554`）读取预览路径 `room-{教室Id}`，不会为录制再次连接摄像头，也不会修改或重建正在预览的路径。因此开始/停止录像不会断开 WebRTC 预览；停止录像只删除独立录像路径。该 RTSP 中转源地址会携带服务端按教室签发的 `roomControlRelayToken`，鉴权回调会校验令牌与回环来源；RTSP 监听地址必须固定为 `127.0.0.1:8554`，不要暴露到网络。摄像头地址只接受 IPv4 地址，不支持主机名。

防火墙应只向需要预览的客户端开放 MediaMTX 的 TCP 8889 和 UDP 8189；TCP 9997 的 Control API 保持在本机回环地址，不要暴露到局域网或公网。MediaMTX 所在主机还需能访问摄像头的 RTSP 端口（通常为 TCP 554）。MediaMTX 负责协议转发，不会转码；为保证浏览器兼容性，摄像头应输出 WebRTC 浏览器支持的编码（通常为 H.264）。

录像文件名中的时间按 RoomControl 主机的系统本地时区解析；如果 MediaMTX 独立部署，须使两台主机的系统时区一致。

录像开始、结束和结束时扫描到的 MP4 片段会写入 API 日志；根据文件名时间与 MP4 时长估算的片段间隙超过 1 秒时会记录警告，时间仅供排查，不能替代视频内容核验。RoomControl 管理的 MediaMTX 输出也写入 API 日志，其警告和错误分别使用警告和错误级别。若启动日志提示所启动的 MediaMTX 已退出但 Control API 仍有响应，可能是其他实例占用了端口；该实例的输出不会被当前 RoomControl 捕获，应检查并保留该实例自己的日志。独立部署的 MediaMTX 也需要自行配置和保留日志。默认 API 日志位于数据目录的 `logs` 子目录，按天和大小滚动，最多保留 14 个文件。

部署后直接在「教室设备」中填写摄像头 RTSP URL，并在独立字段中填写用户名和密码；不要把凭据嵌入 URL。密码仍由 RoomControl 加密存储。

停止或卸载服务：

```powershell
.\install.ps1 -RemoveService
```

可使用安装目录中的 `Start-RoomControl.ps1` 和 `Stop-RoomControl.ps1` 手动启动或停止；检测到 Windows 服务时这两个脚本会操作服务。

---

## 方式二：离线发布包

### 1. 在打包机构建

打包机需要 Windows、.NET 10 SDK 和 Node.js 20.19+。打包前须在 `backend\RoomControl.Api\mediamtx` 准备版本为 1.23.0 的 `mediamtx.exe`、`mediamtx.yml` 和 `LICENSE`；打包时直接复制这些文件，不会下载 MediaMTX。前端及 .NET 依赖还原仍可能需要网络。在项目根目录运行：

```powershell
.\publish.ps1
```

输出：

- `artifacts\RoomControl-<版本>-win-x64\`：可直接复制的发布目录
- `artifacts\RoomControl-<版本>-win-x64.zip`：发布压缩包（脚本同时打印 SHA256）

版本号默认取 `git describe --tags --always`，可用 `-Version` 指定，例如 `.\\publish.ps1 -Version 1.0.0`（仅用于发布目录与压缩包命名）；程序集内展示的模块版本由 [backend/Directory.Build.props](../backend/Directory.Build.props) 按 Git 提交数自动生成。

### 2. 在目标机安装

目标机只需预装 **.NET 10 ASP.NET Core 运行时**和 .NET 10 桌面运行时，无需 SDK 或 Node.js。

将压缩包解压到任意目录，以管理员身份运行：

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\Install-RoomControl.ps1 -AllowInsecureHttp
```

安装行为与源码部署一致：选择盘符后使用对应的程序、数据和录像目录，生成 `Start-RoomControl.ps1`/`Stop-RoomControl.ps1`，安装托盘程序并创建公共开始菜单快捷方式。

支持的参数与 `install.ps1` 一致，此外还包括 `-SourceDirectory`。

---

## 3. Linux 无头部署（systemd）

Linux 使用跨平台 API，不包含 WPF 托盘管理器。Windows PowerShell 安装器和 Windows x64 离线发布包不适用于 Linux。

### 构建发布文件

在 Linux 构建机或交叉发布环境准备 .NET 10 SDK、Node.js 20.19+，先构建网页并将产物放入 API 静态文件目录，再发布 API：

```bash
cd web
npm ci
npm run build
mkdir -p ../backend/RoomControl.Api/wwwroot
cp -a dist/. ../backend/RoomControl.Api/wwwroot/
cd ..
dotnet publish backend/RoomControl.Api/RoomControl.Api.csproj \
  -c Release -r linux-x64 --self-contained false \
  -o artifacts/RoomControl-linux-x64
dotnet publish backend/RoomControl.Gateway.Host/RoomControl.Gateway.Host.csproj \
  -c Release -r linux-x64 --self-contained false \
  -o artifacts/RoomControl-linux-x64/gateway
dotnet publish backend/RoomControl.Media.Host/RoomControl.Media.Host.csproj \
  -c Release -r linux-x64 --self-contained false \
  -o artifacts/RoomControl-linux-x64/mediahost
```

目标机需安装 .NET 10 ASP.NET Core 运行时。将发布目录放到 `/opt/roomcontrol`，并创建独立服务账号及可写数据目录：

```bash
sudo useradd --system --home /var/lib/roomcontrol --shell /usr/sbin/nologin roomcontrol
sudo install -d -o roomcontrol -g roomcontrol -m 0750 \
  /var/lib/roomcontrol /var/lib/roomcontrol/keys \
  /var/lib/roomcontrol/backups /var/log/roomcontrol
sudo chown -R root:root /opt/roomcontrol
```

将以下内容保存到 `/etc/roomcontrol/roomcontrol.env`，限制文件权限为 `0600`，并替换示例密码和网络配置：

```ini
ASPNETCORE_URLS=http://127.0.0.1:5000
ConnectionStrings__RoomControl=Data Source=/var/lib/roomcontrol/roomcontrol.db
# 可选；默认使用同目录的 roomcontrol.media.db，必须与核心库分开。
ConnectionStrings__Media=Data Source=/var/lib/roomcontrol/roomcontrol.media.db
DataProtection__KeysPath=/var/lib/roomcontrol/keys
Diagnostics__LogDirectory=/var/lib/roomcontrol/logs
Backup__Directory=/var/lib/roomcontrol/backups
Authentication__AdminUser=admin
Authentication__AdminPassword=replace-with-a-strong-password
Authentication__RequireHttps=true
Site__TimeZoneId=Asia/Shanghai
# 媒体服务默认使用独立进程；密钥请使用随机值并妥善保管，与媒体服务配置一致。
MediaHost__Mode=Remote
MediaHost__Endpoint=http://127.0.0.1:5092
# 必须替换为随机生成的至少 32 字节密钥；示例占位符会被启动校验拒绝
MediaHost__SharedKey=replace-with-a-random-secret-at-least-32-bytes
# CIP 网关默认使用独立进程；密钥请使用随机值并妥善保管，与网关服务配置一致。
ControllerGateway__Mode=Remote
ControllerGateway__Endpoint=http://127.0.0.1:5091
# 必须替换为随机生成的至少 32 字节密钥；示例占位符会被启动校验拒绝
ControllerGateway__SharedKey=replace-with-a-random-secret-at-least-32-bytes
```

为独立媒体服务单独创建权限为 `0600` 的 `/etc/roomcontrol/mediahost.env`：

```ini
ASPNETCORE_ENVIRONMENT=Production
MediaHost__ListenUrl=http://127.0.0.1:5092
MediaHost__CoreEndpoint=http://127.0.0.1:5000
# 与 API 配置一致，且不能使用示例占位符
MediaHost__SharedKey=replace-with-the-same-random-secret-at-least-32-bytes
ConnectionStrings__Media=Data Source=/var/lib/roomcontrol/roomcontrol.media.db
Camera__MediaMtxApiUrl=http://127.0.0.1:9997
RecordingStorage__Root=/var/lib/roomcontrol/recordings
```

首次启用前需先初始化媒体数据库：停止 API 与媒体服务后以进程内模式运行一次初始化：

```bash
sudo -u roomcontrol env \
  MediaHost__Mode=InProcess \
  ConnectionStrings__RoomControl='Data Source=/var/lib/roomcontrol/roomcontrol.db' \
  ConnectionStrings__Media='Data Source=/var/lib/roomcontrol/roomcontrol.media.db' \
  DataProtection__KeysPath=/var/lib/roomcontrol/keys \
  Authentication__AdminUser=admin \
  /usr/bin/dotnet /opt/roomcontrol/RoomControl.Api.dll --init-database
```

创建 `/etc/systemd/system/roomcontrol-media.service`：

```ini
[Unit]
Description=RoomControl Media Host
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=roomcontrol
Group=roomcontrol
WorkingDirectory=/opt/roomcontrol/mediahost
EnvironmentFile=/etc/roomcontrol/mediahost.env
ExecStart=/usr/bin/dotnet /opt/roomcontrol/mediahost/RoomControl.Media.Host.dll
Restart=on-failure
RestartSec=5
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
ReadWritePaths=/var/lib/roomcontrol

[Install]
WantedBy=multi-user.target
```

使 API 服务依赖媒体服务，`roomcontrol.service` 的 `[Unit]` 中增加 `After=roomcontrol-media.service` 与 `Wants=roomcontrol-media.service`。无需独立进程时可在 API 环境文件中改为 `MediaHost__Mode=InProcess` 并停用媒体服务。

为网关单独创建权限为 `0600` 的 `/etc/roomcontrol/gateway.env`，其中只放网关所需密钥和监听地址：

```ini
ASPNETCORE_ENVIRONMENT=Production
Gateway__ListenUrl=http://127.0.0.1:5091
Gateway__SharedKey=replace-with-the-same-random-secret-at-least-32-bytes
```

创建 `/etc/systemd/system/roomcontrol-gateway.service`：

```ini
[Unit]
Description=RoomControl CIP Gateway
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=roomcontrol
Group=roomcontrol
WorkingDirectory=/opt/roomcontrol/gateway
EnvironmentFile=/etc/roomcontrol/gateway.env
ExecStart=/usr/bin/dotnet /opt/roomcontrol/gateway/RoomControl.Gateway.Host.dll
Restart=on-failure
RestartSec=5
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

网关宿主已启用 Windows Service 生命周期支持；Linux 由 systemd 以普通进程托管，需将 API、媒体服务与网关服务都设为开机启动。网关配置不包含数据库连接串、录像目录或 Data Protection 密钥。默认仅监听 loopback，跨主机通信须改为 HTTPS 并配置服务器证书。无需独立进程时可在 API 环境文件中改为 `ControllerGateway__Mode=InProcess` 并停用网关服务。

创建 `/etc/systemd/system/roomcontrol.service`：

```ini
[Unit]
Description=RoomControl API
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=roomcontrol
Group=roomcontrol
WorkingDirectory=/opt/roomcontrol
EnvironmentFile=/etc/roomcontrol/roomcontrol.env
ExecStart=/usr/bin/dotnet /opt/roomcontrol/RoomControl.Api.dll
Restart=on-failure
RestartSec=5
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
ReadWritePaths=/var/lib/roomcontrol /var/log/roomcontrol

[Install]
WantedBy=multi-user.target
```

启动并查看服务：

```bash
sudo chmod 0600 /etc/roomcontrol/roomcontrol.env
sudo systemctl daemon-reload
sudo systemctl enable --now roomcontrol
sudo systemctl status roomcontrol
journalctl -u roomcontrol -f

sudo chmod 0600 /etc/roomcontrol/mediahost.env
sudo systemctl enable --now roomcontrol-media
sudo systemctl status roomcontrol-media

# 独立 CIP 网关（默认启用）：
sudo chmod 0600 /etc/roomcontrol/gateway.env
sudo systemctl enable --now roomcontrol-gateway
sudo systemctl status roomcontrol-gateway
```

### 忘记管理员密码

如果仍有另一名管理员，可在“用户管理”中修改密码。若无法登录任何管理员，需能访问服务器本机，并用有权读写数据库的交互式终端运行维护命令。先停止 API 服务；命令只重置指定的、已启用的管理员，不会创建账号。新密码通过隐藏提示输入两次，不要将密码放入命令参数或环境变量。

Windows 服务部署示例（在安装目录运行，并确保命令使用与服务相同的数据库配置）：

```powershell
Stop-Service -Name RoomControl
.\RoomControl.Api.exe --reset-admin-password admin
Start-Service -Name RoomControl
```

Linux systemd 部署示例；连接串、管理员用户名和密钥目录必须与服务配置一致，并以服务账号运行以保留数据文件权限：

```bash
sudo systemctl stop roomcontrol
sudo -u roomcontrol env \
  ConnectionStrings__RoomControl='Data Source=/var/lib/roomcontrol/roomcontrol.db' \
  Authentication__AdminUser=admin \
  DataProtection__KeysPath=/var/lib/roomcontrol/keys \
  /usr/bin/dotnet /opt/roomcontrol/RoomControl.Api.dll --reset-admin-password admin
sudo systemctl start roomcontrol
```

重置后旧登录会话立即失效；管理员需用新密码重新登录。此流程需要服务器操作系统访问权限，不提供登录页或远程免认证找回功能。若命令失败，确认服务已停止、目标账号已启用且拥有管理员角色，并检查数据库配置与文件权限。

若启用摄像头中转，将与目标机架构匹配的 MediaMTX 可执行文件放在 `/opt/roomcontrol/mediamtx/mediamtx`，并提供对应配置；也可设置 `Camera__MediaMtx__Enabled=false`，不使用摄像头功能。MediaMTX Control API 应仅绑定回环地址。持久化数据库、Data Protection 密钥及备份目录必须位于服务账号可写的位置。

Linux 服务只监听回环地址，建议通过 Nginx/Apache 提供 HTTPS，并按下文配置可信代理、`X-Forwarded-*` 头和实时通道 WebSocket 转发。不要把明文 HTTP 或 MediaMTX Control API 暴露到非可信网络。

---

## 4. HTTPS 反向代理（生产推荐）

生产环境默认拒绝非 HTTPS 请求（回环访问除外）。如需从其他电脑访问，请配置 HTTPS 反向代理（如 Nginx、IIS、Apache），并转发以下头：

- `X-Forwarded-For`：真实客户端 IP
- `X-Forwarded-Proto`：原始协议（http/https）
- `X-Forwarded-Host`：原始主机名

代理还须支持 `/ws/control` 的 WebSocket 升级。对于可信代理，后端也接受 WebSocket 请求的 `ws`/`wss` 转发协议，并分别按 `http`/`https` 校验来源。

反向代理应将后端监听限制在回环地址，并通过 `-KnownProxies` 指定代理 IP，避免不可信来源伪造转发头。

```powershell
.\install.ps1 -InstallAsService -ListenUrl "http://127.0.0.1:5000" -RequireHttps `
  -KnownProxies "10.0.0.10" `
  -AllowedOrigins "https://room.example.com" `
  -ServiceAccount "NT AUTHORITY\LocalService"
```

若代理改写了 `Host`，可通过 `Security:AllowedOrigins`（环境变量如 `Security__AllowedOrigins__0=https://room.example.com`）补充浏览器实际访问的来源，否则跨站来源校验会返回 `403`。

> 不要将明文 HTTP 服务直接暴露到公网。如确需在可信内网使用 HTTP，安装时显式传入 `-AllowInsecureHttp`，并了解登录密码和会话 Cookie 可能被窃听的风险。

---

## 5. 备份与恢复

### 自动备份

平台每天凌晨 2 点（站点时区）分别为核心数据库和已初始化的媒体数据库使用 SQLite `VACUUM INTO` 生成一致性快照，写入 `<数据目录>\backups`；两类快照分别默认保留 14 份。文件名以 `roomcontrol-` 和 `roomcontrol-media-` 区分。

管理员也可调用 `POST /api/backups` 手动触发备份。

### 手动备份建议

建议定期整体备份数据目录（含 `roomcontrol.db`、`roomcontrol.media.db`、`keys` 密钥环、`backups`）以及录像根目录。密钥环丢失后，既有会话失效且摄像头密码无法解密。手动指定 `ConnectionStrings__Media` 到数据目录外时，也要同步纳入备份。

### 升级与回滚

升级时再次运行安装脚本会保留数据库并跳过凭据提示，沿用现有管理员账号与密码；已配置的媒体服务共享密钥也会沿用，脚本会同时更新 API 与 `mediahost` 的配置文件。初始管理员密码只在数据库首次创建管理员时生效。

首次启用媒体存储分离时，API 会把旧核心库中的录像会话、分段、回收站和保留设置复制到媒体库，并校验数量；旧表暂时保留只读，以供回滚。升级到默认启用独立媒体服务的版本时，部署脚本会在旧媒体数据库缺失时先以进程内模式完成这次迁移。升级前请备份两个数据库、全部录像目录和 Data Protection 密钥。

若需回滚到不支持媒体库的旧版，先停止 API 服务与独立媒体服务，并将 API 配置切换为 `MediaHost:Mode=InProcess`（或删除/停用媒体服务），然后使用当前版本的程序执行数据回滚命令；命令成功后再恢复上一版程序文件：

```powershell
.\RoomControl.Api.exe --rollback-media-storage
```

Linux 使用 `dotnet RoomControl.Api.dll --rollback-media-storage`。命令会把当前媒体数据回写旧核心库，并清空媒体库及其迁移标记，以便旧版继续写入、后续升级可重新迁移。命令失败时不得部署旧版；视频文件仍留在原录像目录，程序回滚不会复制或恢复视频文件。

升级前脚本会：

1. 停止旧进程/服务（包括独立媒体服务）。
2. 把当前安装文件完整复制到 `安装目录\previous`（复制完成后写入 `backup-complete.txt` 标记）。
3. 生成 `Rollback-RoomControl.ps1`。

部署脚本的回滚会恢复上一版程序文件、清理新版新增的程序文件（保留 `appsettings*.json` 等配置）。备份只能使用一次。该脚本不负责媒体数据回滚：回退到旧版前必须先成功执行 `--rollback-media-storage`；数据库快照恢复则应同时恢复核心库、媒体库和录像文件。

若升级中途失败，脚本会尝试重新启动此前停止或新建的 Windows 服务，避免平台停在停止状态。

---

## 6. 单实例限制

同一 SQLite 数据库只允许一个 API 进程（数据库旁的 `.lock` 文件提供跨进程保护），避免定时任务和设备连接重复执行。若确需多实例，请为每个实例配置独立数据库并评估实时推送/定时任务的分工（当前实时通道为单进程内存订阅，不跨节点广播）；当前版本不提供多节点横向扩展。

---

## 7. 故障排查

| 问题 | 可能原因 | 解决办法 |
|---|---|---|
| API 启动失败 | 配置错误、端口被占用、数据库权限不足 | 查看控制台输出或 `<数据目录>\logs\api-error.log` |
| 托盘图标灰色 | 未配置安装目录 | 右键“设置”，选择包含 `RoomControl.Api.dll` 的安装目录 |
| 托盘图标红色 | 健康检查失败 | 查看 `<数据目录>\logs\api-error.log`，常见原因为数据库不存在或端口被占用 |
| 无法从其他电脑访问 | 防火墙未放行、未配置反向代理 | 放行对应端口，或配置 HTTPS 反向代理并转发 `X-Forwarded-*` 头 |
| 登录限流 | 短时间内尝试次数过多 | 等待限流窗口过期，或调整 `RateLimiting:LoginPermitLimit` |
