# RoomControl 管理器

`RoomControl.Tray.exe` 是随安装包部署的 Windows 通知区域程序，用于在无人值守的教室现场启动、停止、重启 RoomControl 平台，以及调整安装目录、录像目录和开机自启动。程序常驻通知区域，不显示主窗口。

程序声明 PerMonitorV2 DPI 感知，设置窗口按 96 DPI 设计并由 WinForms 随显示器缩放，通知区域图标也按系统小图标尺寸生成，适配 100%–200% 缩放和不同 DPI 的多显示器环境。

## 环境要求

- Windows 10/11，已安装 .NET 10 Desktop Runtime（托盘管理器使用 WPF）。
- 平台本体所需的 .NET 10 ASP.NET Core 运行时。
- 安装或升级时仍需管理员权限；托盘程序本身以当前用户权限运行，不需要管理员权限。

## 安装位置

`install.ps1` 或离线包中的 `Install-RoomControl.ps1` 会把托盘程序发布到安装目录，例如：

```text
X:\RoomControl\Program\
  RoomControl.Api.dll
  RoomControl.Tray.exe
  RoomControl.Tray.exe.config
  mediamtx\mediamtx.exe
  mediamtx\LICENSE
  Start-RoomControl.ps1
  Stop-RoomControl.ps1
```

部署脚本还会：

- 在公共开始菜单创建 `RoomControl\RoomControl 管理器` 快捷方式；
- 写入托盘程序目录下的 `RoomControl.Tray.json`；安装目录、数据目录和端口以本次部署参数为准，升级时保留开机自启动与“托盘启动时自动启动平台”偏好。
- 启动平台时把 `DataProtection__KeysPath` 指向 `<数据目录>\keys`，用于持久化 Cookie 与摄像头密码的加密密钥；该目录需与数据库一起备份。
- 默认启用独立媒体服务与 CIP 网关时，托盘分别按 `<程序目录>\mediahost` 与 `<程序目录>\gateway` 内的生产配置后台启动 `RoomControl.Media.Host.dll`、`RoomControl.Gateway.Host.dll` 并等待存活检查，再启动 API；停止平台时一并终止这些进程，并把日志写入 `<数据目录>\logs\media-out.log`、`media-error.log`、`gateway-out.log`、`gateway-error.log`。
- 将 MediaMTX 配置保存在 `<数据目录>\mediamtx.yml`；API 进程树负责其启动和停止，升级不会覆盖用户配置。

安装进程以管理员身份运行，因此不会直接启动托盘程序，避免通知区域出现提权实例。安装完成后从开始菜单启动即可；托盘程序会识别安装脚本已经启动的平台进程。

使用 `-InstallAsService` 部署时，API 由 Windows 服务托管，`RoomControl.Tray.json` 中的“托盘启动时自动启动平台”会强制写为 `false`，避免托盘再启动一个进程触发单实例保护。日常启停请使用服务管理器、`Start-RoomControl.ps1`/`Stop-RoomControl.ps1`，或 `Deploy-RoomControl.ps1 -RemoveService` 卸载服务；托盘保留状态查看、打开管理界面与日志等监控功能。

## 使用

启动后通知区域出现 RoomControl 图标。右键菜单包括：

| 菜单项 | 行为 |
| --- | --- |
| 状态 | 显示运行中、已停止、健康检查失败或未配置；运行时附带进程 PID |
| MediaMTX | 显示控制接口运行中、不可用或状态未知 |
| 打开管理界面 | 在默认浏览器打开 `http://127.0.0.1:<端口>` |
| 启动平台 | 启动当前安装目录中的独立媒体服务、CIP 网关（默认启用）与 API |
| 停止平台 | 终止当前安装目录对应的 API、独立媒体服务与 CIP 网关进程树 |
| 重启平台 | 先停止再启动 |
| 开机自动启动 | 切换当前用户登录时是否自动运行托盘程序 |
| 设置... | 修改安装目录、数据目录、录像目录、端口和监听地址 |
| 打开日志目录 | 打开 `<数据目录>\logs` |
| 退出（停止平台） | 确认后停止平台并退出托盘程序 |

双击图标时：平台运行中则打开管理界面，否则打开设置窗口。重复启动托盘程序不会创建第二个实例，而是唤醒已有实例并打开设置窗口。

托盘每 5 秒刷新一次状态，通过 `/health` 判断进程是否真正可用，并通过 `/health/mediamtx` 检查 MediaMTX 控制接口；平台不可达时 MediaMTX 状态为未知。进程存在但健康检查失败时，图标显示红色，菜单会提示查看日志。

API 启动时等待 MediaMTX Control API 就绪；MediaMTX 启动失败会使 API 启动失败。停止 API 进程树或 Windows 服务会一并停止 MediaMTX。

## 设置

| 设置项 | 默认值 | 说明 |
| --- | --- | --- |
| 安装目录 | 安装目录本身 | 必须包含 `RoomControl.Api.dll` |
| 数据目录 | 所选盘符的 `RoomControl\Data` | SQLite 数据库、`keys` 密钥环、`backups` 备份与 API 日志所在目录 |
| 录像目录 | 所选盘符的 `RoomControl\Recordings` | 可浏览选择服务器上的绝对路径；留空使用部署配置或数据库同目录的 `recordings`。路径不能包含 `%`，且 API 运行账户必须有写入权限 |
| 监听端口 | `5000` | 1–65535；保存后需要重启平台 |
| 监听地址 | `0.0.0.0` | `0.0.0.0` 允许局域网访问，`127.0.0.1` 仅本机访问 |
| 开机时自动启动托盘程序 | 关闭 | 写入当前用户 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |
| 托盘启动时自动启动平台 | 开启 | 托盘启动后若平台未运行则自动启动 |

修改目录时，设置窗口会提示保存后需要重启平台。修改数据目录或录像目录时，托盘先停止平台，再迁移数据库、媒体数据库、密钥、备份、日志、MediaMTX 配置和受影响的录像，并更新核心库与媒体库中的录像及回收站路径；保存配置后删除已迁移的原文件并启动平台。正在录制的录像会因停止平台而中断。目标文件已存在、目录互相包含或迁移失败时不会覆盖目标；配置不会生效，请检查提示后重试。迁移完成后如果原文件清理失败，托盘会提示手动清理。建议迁移前备份数据。

只修改安装目录或监听设置时，如果平台正在运行，托盘会提示是否立即重启：选择“是”会先用旧配置停止平台，再应用新配置并启动；选择“否”会停止平台，让新配置在下次启动时生效。

Windows 服务部署时，托盘仅提供状态监控，不会用托盘配置启动服务；此时应通过部署配置设置录像目录。

如果数据库不存在，启动会失败并提示先运行安装脚本完成首次启动。托盘不保存管理员密码，也不会在启动时重置已有账号密码。

## 配置文件

默认读写托盘程序当前目录下的 `RoomControl.Tray.json`，例如 `X:\RoomControl\Program\RoomControl.Tray.json`。安装脚本为执行安装的用户授予该文件的写入权限；其他运行用户需要自行获得写入权限，否则保存时会提示失败，不会改写用户目录中的配置。程序目录不能创建临时文件时，托盘会直接更新配置文件；应避免在保存过程中强制终止进程或断电。

升级安装时，安装脚本保留与本次安装匹配的托盘偏好和录像目录。

测试或便携运行时可用 `--config <路径>` 指定其他配置文件：

```powershell
.\RoomControl.Tray.exe --config .\RoomControl.Tray.json
```

示例：

```json
{
  "installDir": "C:\\RoomControl\\Program",
  "dataDir": "C:\\RoomControl\\Data",
  "port": 5000,
  "listenHost": "0.0.0.0",
  "autoStartWithWindows": false,
  "startPlatformOnTrayLaunch": true,
  "recordingRoot": "C:\\RoomControl\\Recordings"
}
```

配置文件不存在时，托盘会尝试从同目录的 `Start-RoomControl.ps1` 推断安装目录、数据目录和监听地址。无法推断时保持默认值并提示完成设置。

使用默认录像目录的新安装会将该目录写入 `recordingRoot`；升级时保留原设置，并为缺少该字段且仍使用默认目录的配置补全。配置中的 `recordingRoot` 为空时，设置窗口显示部署配置中的录像目录，没有部署配置时显示数据目录下的 `recordings`。保存设置后该路径用于新录像。

## 状态页模块控制

设置页「服务状态」仅提供启动按钮；模块控制接口在托盘部署下通过命名管道（`RoomControl.Tray.Activate`）委托本程序执行，命令格式为 `module <api|media|controller-gateway> <start|stop|restart>`，接口仍支持停止与重启：

- `api`：只启动、停止或重启 API 进程，独立媒体服务与 CIP 网关保持运行；重启后 API 会重新连接它们。
- `media` / `controller-gateway`：只启动、停止或重启对应的独立宿主进程；进程内模式返回错误，不执行操作。
- 托盘正在执行其他操作时返回忙提示；执行结果写回调用方并刷新托盘状态。
- 服务部署（`InstallAsService`）时不由托盘控制模块，API 直接操作对应的 Windows 服务；服务名通过 `appsettings.Production.json` 的 `ModuleControl` 配置提供。

## 进程与日志

- 托盘只管理命令行中引用了当前安装目录 `RoomControl.Api.dll` 或 `RoomControl.Api.exe` 的进程，避免误停机器上的其他 `dotnet` 进程。
- 启动 API 时设置 `ASPNETCORE_ENVIRONMENT=Production`、`ConnectionStrings__RoomControl`、`DataProtection__KeysPath` 和 `ASPNETCORE_URLS`；管理员用户名由安装脚本写入的生产配置提供，录像目录非空时另设置 `RecordingStorage__Root`。
- 启动独立媒体服务时设置 `ASPNETCORE_ENVIRONMENT=Production`、`ConnectionStrings__Media`（指向当前数据目录的 `roomcontrol.media.db`）、`MediaHost__CoreEndpoint`（当前 API 的回环地址），录像目录非空时同样设置 `RecordingStorage__Root`；共享密钥与监听地址来自 `mediahost\appsettings.Production.json`。
- 启动独立 CIP 网关时设置 `ASPNETCORE_ENVIRONMENT=Production`，工作目录为 `<程序目录>\gateway`，共享密钥与监听地址来自 `gateway\appsettings.Production.json`。
- API 结构化日志写入 `<数据目录>\logs\api-YYYYMMDD.log`（按天或 20 MB 滚动，保留 14 天）；控制台输出仍由托盘追加到 `api-out.log` 与 `api-error.log`。
- 托盘自身日志位于 `%LocalAppData%\RoomControl\logs\tray.log`，超过 1 MB 时轮转为 `tray.log.1`。

## 命令行参数

| 参数 | 用途 |
| --- | --- |
| `--autostart` | 由开机自启动注册表项传入；不阻止 `startPlatformOnTrayLaunch` 行为 |
| `--start` | 托盘启动后立即尝试启动平台 |
| `--settings` | 托盘启动后打开设置窗口 |
| `--config <路径>` | 使用指定配置文件 |

## 故障排查

1. 图标灰色且状态为“未配置”：右键“设置”，选择包含 `RoomControl.Api.dll` 的安装目录。
2. 图标红色且提示健康检查失败：打开日志目录查看 `api-error.log`；常见原因是数据库不存在、端口被占用或数据库文件权限不足。
3. 启动提示端口被占用：在设置中更换端口，或停止占用该端口的程序；修改后重启平台。
4. 开机没有自动启动：确认“开机自动启动”已勾选，并检查 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 中是否存在 `RoomControl.Tray`；组策略或安全软件可能阻止该注册表项。
5. 安装后没有出现托盘图标：安装程序不会从提权进程启动托盘，请从开始菜单手动启动一次。
6. 需要完全停止：右键托盘图标选择“退出（停止平台）”，或在安装目录运行 `Stop-RoomControl.ps1`。

## 开发验证

```powershell
dotnet build backend\RoomControl.Tray\RoomControl.Tray.csproj -c Release
```

托盘项目目标框架为 `net10.0-windows`，使用 WPF。发布命令与 API 一起由 `install.ps1` / `publish.ps1` 调用，不需要单独打包。
