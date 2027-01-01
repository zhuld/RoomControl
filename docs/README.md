# RoomControl 技术文档

本目录包含 RoomControl 平台的全部技术文档与用户指南。文档按受众和用途分组，建议先阅读 [架构概述](./architecture.md) 以了解系统整体设计，再根据角色选择对应文档。

---

## 文档导航

### 入门与部署

| 文档 | 说明 | 适用对象 |
|---|---|---|
| [快速开始（开发环境）](./getting-started.md) | 本地开发环境搭建、首次运行、调试技巧 | 开发者 |
| [生产部署指南](./deployment.md) | Windows 安装器与离线包、Linux systemd 无头部署、HTTPS 反向代理、升级与回滚 | 运维人员 |

### 系统设计

| 文档 | 说明 | 适用对象 |
|---|---|---|
| [系统架构](./architecture.md) | 分层架构、状态链路、实时一致性、数据库设计原则 | 架构师 / 开发者 |
| [安全模型](./security.md) | 认证、授权、限流、数据保护、安全配置最佳实践 | 安全管理员 / 开发者 |

### API 与数据

| 文档 | 说明 | 适用对象 |
|---|---|---|
| [API 参考](./api.md) | REST 端点、实时事件、数据模型、错误码、权限矩阵 | 开发者 / 集成方 |
| [实时通道协议](./realtime-protocol.md) | 纯 WebSocket 消息格式、订阅、心跳、关闭码与重连约定 | 开发者 / 集成方 |
| [数据库参考](./database.md) | 表结构、索引、删除行为与升级 | 数据库管理员 / 开发者 |

### 运维与用户

| 文档 | 说明 | 适用对象 |
|---|---|---|
| [托盘管理器指南](./tray.md) | RoomControl.Tray.exe 安装、设置、故障排查、命令行参数 | 现场运维 |
| [用户操作指南](./user-guide.md) | 登录、教室操作、系统配置、视频录像、操作记录、常见问题 | 最终用户 |

### 中控协议

| 文档 | 说明 | 适用对象 |
|---|---|---|
| [中控协议索引](./controller-protocols/README.md) | 已实现协议列表、文档约定 | 集成开发者 |
| [Crestron CIP](./controller-protocols/crestron-cip.md) | CIP Raw 报文格式、注册流程、Join 状态与指令、心跳与断连 | 集成开发者 |

---

## 文档约定

- 路径中的相对链接均基于仓库根目录。
- 代码块中的 PowerShell 命令需在管理员 PowerShell 中执行（如涉及安装、端口放行、服务注册等）。
- Windows 安装时 `<数据目录>` 默认为所选盘符的 `RoomControl\Data`，可通过安装参数自定义；旧安装可能使用其他路径。
- API 契约随构建自动导出至 `docs/openapi/RoomControl.Api.json`，前端类型由 `npm run gen:api` 生成；CI 会校验两份生成物与代码一致。

---

## 贡献文档

如需新增或修改文档：

1. 新增中控协议时，在 `docs/controller-protocols/` 下新增 Markdown 文件，并在 [中控协议索引](./controller-protocols/README.md) 中登记。
2. 变更 API 端点或字段时，同步更新 `docs/api.md` 与前端类型定义；CI 会通过 `git diff --exit-code` 检查 OpenAPI 契约是否最新。
3. 变更数据库实体时，同步更新数据库模型、`DatabaseInitializerTests.cs` 与 `docs/database.md`；已知结构升级须先备份并测试回滚，未知结构仍拒绝启动。
