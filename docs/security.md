# 安全模型与最佳实践

本文档说明 RoomControl 的认证、授权、限流、数据保护及安全配置建议，帮助管理员在生产环境中安全部署平台。

---

## 1. 认证与会话

### 会话机制

- 登录成功后服务端下发 Cookie `RoomControl.Auth`：
  - `HttpOnly`：JavaScript 无法读取，防止 XSS 窃取。
  - `SameSite=Strict`：跨站请求不发送 Cookie，防止 CSRF。
  - 滑动过期 8 小时：每次请求重置过期时间。
  - HTTPS 请求下附带 `Secure`：仅通过加密通道传输。
- 生产环境默认拒绝非 HTTPS 请求（回环访问除外）。如需启用非回环 HTTP，必须显式配置 `Authentication:AllowInsecureHttp=true`，此时密码和会话 Cookie 可能被网络窃听。
- 设置 `Authentication:RequireHttps=true` 可强制 Cookie 始终附带 `Secure`。

### 账号校验

- 每次请求都会重新校验账号是否仍然存在且启用：
  - 账号被禁用或删除后，会话立即失效（返回 `401`）。
  - 角色被调整后，新权限立即生效。
- 密码修改或管理员重置密码会轮换账号安全戳，此前签发的 Cookie 立即失效，需要重新登录。
- 已建立的 SignalR 长连接同样会在账号被禁用、删除、降权或修改密码后立即断开；服务端还会定期复核连接对应的账号状态与管理员订阅权限。
- 启动时会为空安全戳的旧账号生成安全戳；这些账号原有的登录会话失效，需重新登录。
- 未认证返回 `401`，已认证但角色不足返回 `403`，两者均为空响应体（Cookie 认证不重定向到登录页）。
- 忘记所有管理员密码时，只能由有服务器主机访问权限的操作者停止 API 后运行本地维护命令重置启用的管理员；命令使用隐藏交互提示，不提供远程免认证或登录页找回入口。

### 密码存储

- 使用 PBKDF2-SHA256（210,000 次迭代，每账号独立随机盐）存储密码。
- 登录时对不存在的账号也执行相同的 KDF 与固定时间比较，避免通过响应差异判断账号是否存在。
- 超长输入在 KDF 之前直接拒绝，防止拒绝服务攻击。
- 密码长度要求：
  - 管理员：12–128 字符
  - 操作员 / 观看员：8–128 字符

---

## 2. 角色与权限

| 角色标识 | 显示名 | 权限范围 |
|---|---|---|
| `admin` | 管理员 | 全部配置、用户管理、站点品牌、控制指令、定时任务、手动任务、通讯监视、操作日志 |
| `operator` | 操作员 | 查看状态、查看操作日志、发送控制指令、创建/修改/暂停/恢复/触发/删除定时任务、手动任务 |
| `viewer` | 观看员 | 只读：查看教室、控制点状态与中控在线情况，不可见操作按钮与操作日志 |

### 权限策略

- `AdminOnly`：仅 `admin` 可访问（用户管理、站点配置、楼栋/楼层、教室、中控、控制点维护等）。
- `OperatorOrAdmin`：`admin` 或 `operator` 可访问（控制指令、定时任务、手动任务等）。
- 未标注策略的业务端点：任意已登录角色（含 `viewer`）可访问（查询类接口）。

### 特殊限制

- 不能修改自己的角色，也不能禁用自己的账号。
- 至少保留一名启用的管理员：禁用或降级最后一名启用管理员时返回 `409`。
- 不能删除自己的账号，也不能删除最后一名启用的管理员。
- `viewer` 没有操作记录页面，调用 `/api/logs` 返回 `403`。
- 中控连接在每次连接或重连时解析主机名，仅连接允许的 IPv4 地址；回环、链路本地、多播、未指定地址及 IPv6 地址会被排除。已有配置也受到此限制；解析结果中同时包含允许和禁止的地址时，仅使用允许的地址。

---

## 3. 限流

### 接口限流

| 端点 | 维度 | 限制 | 超出时 |
|---|---|---|---|
| `POST /api/auth/login` | 来源 IP | 每分钟 20 次 | `429` |
| 录像片段下载与预览 | 来源 IP | 独立令牌桶：容量 300、每秒补充 150，最多排队 16 个请求 | `429` |
| 其余 `/api/*` | 来源 IP | 每分钟 300 次 | `429` |

登录和通用 API 的限流阈值可通过配置覆盖：
- `RateLimiting:LoginPermitLimit`
- `RateLimiting:ApiPermitLimit`

### 账号级登录保护

- 同一账号在 15 分钟内连续失败 5 次后锁定 5 分钟。
- 锁定期间与凭据错误一样返回 `401`，不暴露账号状态。
- 登录成功即清除失败计数。
- 失败记录持久化到 `LoginAttempts` 表，服务重启后锁定仍然有效。
- 不存在的用户名同样累计失败，避免通过锁定行为判断账号是否存在。

### 来源 IP 解析

- 通过 `X-Forwarded-For` 等可信代理头解析真实客户端 IP。
- 默认仅信任本机代理。远程代理必须通过 `ForwardedHeaders:KnownProxies` 显式配置，例如：
  ```
  ForwardedHeaders__KnownProxies__0=10.0.0.10
  ```
- 部署脚本支持 `-KnownProxies` 参数。

---

## 4. 跨站与请求防护

### 响应头

所有响应附带：
- `X-Content-Type-Options: nosniff`
- `X-Frame-Options: DENY`
- `Referrer-Policy: no-referrer`
- `Cross-Origin-Opener-Policy`
- `Cross-Origin-Resource-Policy`
- `X-Permitted-Cross-Domain-Policies`

HTTPS 请求额外带 `HSTS`。

### CSRF 防护

- 对 `/api` 与 `/hubs` 请求校验 `Origin` 头，与站点不一致时返回 `403`。
- 作为 `SameSite=Strict` Cookie 之外的额外 CSRF 防护层。
- 非浏览器客户端未带 `Origin` 时保持兼容。

### 反向代理来源配置

反向代理改写 `Host` 时，用 `Security:AllowedOrigins`（数组）补充浏览器实际访问的来源：

```
Security__AllowedOrigins__0=https://room.example.com
```

否则跨站来源校验会返回 `403`。

### WebSocket 连接源

- `connect-src` 默认只放行同源与当前主机的 WebSocket。
- 若代理链路需要额外来源，用 `Security:AllowedConnectSources` 追加（数组）。
- 只有非标准代理场景才建议 `Security:AllowAnyWebSocket=true`。

---

## 5. 数据保护

### 敏感数据加密

| 数据 | 加密方式 | 存储位置 |
|---|---|---|
| 用户密码 | PBKDF2-SHA256 | `Users.PasswordHash` + `Users.PasswordSalt` |
| 摄像头密码 | Data Protection (`dp:v1:` 前缀) | `Rooms.CameraPassword` |
| 会话身份 | Cookie (加密签名) | 浏览器 Cookie |
| 数据保护密钥 | Data Protection 密钥环 | `<数据目录>\keys` |

### 密钥环备份

- 摄像头登录密码在数据库中加密保存，配置导出默认脱敏。
- RTSP 源账号密码由 RoomControl 加密落库，但会传给 MediaMTX 以拉取视频；MediaMTX Control API 应仅绑定本机回环地址。
- WebRTC 播放 API 与 MediaMTX 读取均限制为 `operator` / `admin`；MediaMTX 通过 RoomControl HTTP 鉴权回调验证账号，同机回调使用本机地址，远程回调必须使用 HTTPS。Control API 仅在本机监听并从回调中排除。
- RTSP URL 不允许包含凭据或片段；仅大华常见路径 `/cam/realmonitor` 允许数字 `channel` 和 `subtype` 查询参数，避免其他查询参数中的凭据明文落库。
- 密钥环通过 `DataProtection:KeysPath` 持久化，安装包指向 `<数据目录>\keys`。
- **该目录必须与数据库一起备份**。密钥丢失后，既有会话失效且摄像头密码无法解密。
- 导出配置时，`includeSecrets=true` 才包含明文摄像头密码，此类文件应按敏感资料保管。

---

## 6. 操作审计

### 审计范围

中间件记录所有 `/api` 下的 `POST`/`PUT`/`PATCH`/`DELETE` 请求（`GET` 不记录）：

- 不保存请求正文、密码或 Cookie，只记录分类、可读操作名、操作对象、操作者、HTTP 状态码与 UTC 时间。
- 操作对象在请求执行前解析，因此删除操作仍能记录被删除对象及其所属教室。
- 设备上报引起的电平变化与中控上下线由后台写入，操作者分别为「设备」和「系统」。

### 日志分类

| 分类 | 界面标签 | 内容 |
|---|---|---|
| `authentication` | 认证 | 登录、退出、修改密码；对象栏记录来源 IP |
| `configuration` | 配置 | 站点、楼栋/楼层、教室、中控、控制点、账号变更 |
| `camera` | 摄像头 | 云台移动/停止、变焦及预置位保存/调用；对象为操作的教室 |
| `control` | 控制 | 人工下发脉冲，含手动任务执行 |
| `schedule` | 任务 | 定时任务与手动任务的创建/修改/暂停/恢复/删除，以及定时任务后台触发 |
| `state` | 状态 | 设备上报引起的电平变化（仅在真正变化时记录） |
| `connection` | 连接 | 中控连接成功/断开 |

### 保留策略

- 默认保留 60 天，每天凌晨 3 点（站点时区）自动清理，应用启动时也会清理一次。
- 设为 `0` 表示永久保留。
- 管理员可在「配置与接入 · 站点设置」或通过 `PUT /api/logs/settings` 修改保留天数。

---

## 7. 部署安全检查清单

生产环境部署前，请确认以下事项：

- [ ] 使用 HTTPS 反向代理，终止 TLS 并转发 `X-Forwarded-For`、`X-Forwarded-Proto`、`X-Forwarded-Host`。
- [ ] 后端监听限制在回环地址（如 `127.0.0.1:5000`）。
- [ ] 通过 `-KnownProxies` 配置信任的代理 IP。
- [ ] 通过 `-AllowedOrigins` 配置浏览器实际访问的来源。
- [ ] 启用 `-RequireHttps` 强制 Cookie 带 `Secure`。
- [ ] 管理员密码至少 12 个字符，建议定期更换。
- [ ] 配置防火墙，仅放行必要端口，不要将 HTTP 服务暴露到公网。
- [ ] 数据库文件与 `<数据目录>\keys` 密钥环一起定期备份。
- [ ] 启用自动备份（每日 2 点，默认保留 14 份），并定期整体备份数据目录。
- [ ] 升级前备份数据库，验证新版本迁移。

---

## 8. 风险提示

- 明文 HTTP 下，登录密码和会话 Cookie 可能被网络窃听，仅限可信内网临时使用。
- 摄像头密码若丢失密钥环，无法解密，需重新配置。
- 同一 SQLite 数据库只允许一个 API 进程，多实例需配置独立数据库。
- 当前版本不提供多节点横向扩展，适合单站点部署。
