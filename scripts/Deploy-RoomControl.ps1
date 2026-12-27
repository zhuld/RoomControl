param(
    # 待部署的发布文件目录；发布包内的安装脚本默认使用脚本所在目录。
    [string]$SourceDirectory = $PSScriptRoot,
    # -InstallDir 指定应用程序文件的目标目录；空值时由路径解析器确定默认值。
    [string]$InstallDir = "",
    # -DataDir 指定数据库、密钥、日志和备份所在的数据目录。
    [string]$DataDir = "",
    # -RecordingDir 指定录像文件目录；空值时按所选安装盘生成默认路径。
    [string]$RecordingDir = "",
    # -ListenUrl 指定 API 的监听 URL，必须为支持的 HTTP 或 HTTPS URL 格式。
    [string]$ListenUrl = "http://0.0.0.0:5000",
    # 注册为 Windows 服务并随系统自动启动；托盘不再负责拉起 API。
    [switch]$InstallAsService,
    # 仅停止并删除已注册的 Windows 服务，不改动安装文件与数据。
    [switch]$RemoveService,
    # -ServiceName 是创建、启动或删除 Windows 服务时使用的服务名。
    [string]$ServiceName = "RoomControl",
    # 站点时区（Windows 时区 ID，例如 China Standard Time）；仅服务模式写入 appsettings.Production.json。
    [string]$TimeZoneId = "",
    # 强制会话 Cookie 仅经 HTTPS 传输；反向代理终止 TLS 时建议开启。
    [switch]$RequireHttps,
    # 允许非回环地址使用明文 HTTP；客户端密码和会话 Cookie 可被网络窃听。
    [switch]$AllowInsecureHttp,
    # 反向代理改写 Host 时补充浏览器实际访问的来源，例如 https://room.example.com。
    [string[]]$AllowedOrigins = @(),
    # 仅信任这些远程反向代理的 IP 地址转发的 X-Forwarded-* 请求头。
    [string[]]$KnownProxies = @(),
    # Windows 服务运行账户；默认 NT AUTHORITY\LocalService，避免应用进程继承 SYSTEM 权限。
    [string]$ServiceAccount = "NT AUTHORITY\LocalService",
    # 明确接受 LocalSystem 高权限模式；除非显式指定，否则拒绝。
    [switch]$AllowPrivilegedServiceAccount,
    # 由 install.ps1 传入已校验的管理员凭据；发布包内首次安装且未提供时交互输入，已有数据库时忽略。
    [System.Management.Automation.PSCredential]$Credential,
    # -Help 显示离线安装脚本用法后退出。
    [switch]$Help
)

if ($Help) {
    @'
RoomControl 离线安装脚本

用法：
  .\Install-RoomControl.ps1 [参数]

常用参数：
  -Help                  显示此帮助并退出
  -SourceDirectory <路径> 发布文件目录（默认：脚本所在目录）
  -InstallDir <路径>     程序安装目录（默认：所选盘符\RoomControl\Program）
  -DataDir <路径>        数据目录（默认：所选盘符\RoomControl\Data）
  -RecordingDir <路径>   新安装的录像目录（默认：所选盘符\RoomControl\Recordings）
  -ListenUrl <URL>       API 监听地址（默认：http://0.0.0.0:5000）
  -InstallAsService      将 API 注册为 Windows 服务
  -RemoveService         停止并删除 Windows 服务，不改动程序和数据文件
  -ServiceName <名称>    Windows 服务名称（默认：RoomControl）
  -TimeZoneId <ID>       站点时区，例如 China Standard Time
  -RequireHttps          强制会话 Cookie 使用 Secure
  -AllowInsecureHttp     允许非回环 HTTP 明文传输凭据
  -AllowedOrigins <URL>  允许的来源，可传入多个值
  -KnownProxies <IP>     信任的反向代理 IP，可传入多个值
  -ServiceAccount <账户> 服务运行账户（默认：NT AUTHORITY\LocalService）
  -AllowPrivilegedServiceAccount 明确允许使用 LocalSystem

示例：
  .\Install-RoomControl.ps1 -AllowInsecureHttp
  .\Install-RoomControl.ps1 -InstallAsService -RequireHttps -TimeZoneId "China Standard Time"
  .\Install-RoomControl.ps1 -RemoveService
'@
    return
}

# 任何非零错误都终止部署，避免失败后继续启动不完整的安装目录。
$ErrorActionPreference = "Stop"

# $principal 是执行脚本的 Windows 安全主体，用于确认当前进程具备管理员权限。
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
# 稍后需要设置数据目录 ACL，因此要求管理员权限。
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "请以管理员身份运行 PowerShell，再执行此安装脚本。"
}

if ($RemoveService) {
    # $existingService 是按所请求名称查找的现有服务对象；不存在时无需执行删除操作。
    $existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -eq $existingService) {
        Write-Host "未找到名为 $ServiceName 的 Windows 服务。"
        return
    }
    if ($existingService.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force
        $existingService.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "无法删除 Windows 服务 $ServiceName。" }
    Write-Host "已停止并删除 Windows 服务：$ServiceName（安装文件与数据保持不变）。"
    return
}

. (Join-Path $PSScriptRoot "InstallPaths.ps1")
# $paths 是路径解析器返回的三个有效部署路径；以这些规范化结果更新参数变量供下文使用。
$paths = Get-RoomControlInstallPaths -InstallDir $InstallDir -DataDir $DataDir -RecordingDir $RecordingDir
$InstallDir = $paths.InstallDir
$DataDir = $paths.DataDir
$RecordingDir = $paths.RecordingDir

if ($RequireHttps -and $AllowInsecureHttp) {
    throw "-RequireHttps 与 -AllowInsecureHttp 不能同时使用。"
}

# $listenUrlMatch 将监听 URL 分解为协议、主机和可选端口，供后续校验和配置使用。
$listenUrlMatch = [regex]::Match(
    $ListenUrl,
    '^(?<scheme>https?)://(?<host>\[[^\]]+\]|[^/:]+)(?::(?<port>\d+))?$',
    [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
if (-not $listenUrlMatch.Success) {
    throw "无法解析监听地址：$ListenUrl"
}
# $listenScheme 与 $listenHost 分别保存规范化协议及 URL 中的主机部分。
$listenScheme = $listenUrlMatch.Groups['scheme'].Value.ToLowerInvariant()
$listenHost = $listenUrlMatch.Groups['host'].Value
# $listenPort 取显式端口；未显式指定时按 HTTP/HTTPS 采用协议默认端口。
$listenPort = if ($listenUrlMatch.Groups['port'].Success) {
    [int]$listenUrlMatch.Groups['port'].Value
}
elseif ($listenScheme -eq "https") {
    443
}
else {
    80
}
if ($listenPort -lt 1 -or $listenPort -gt 65535) {
    throw "监听端口必须在 1 到 65535 之间：$listenPort"
}

# $hostAddress 去除 IPv6 主机的方括号供 IPAddress 解析；$listenIsLoopback 标记只绑定本机的地址。
$hostAddress = $listenHost.TrimStart('[').TrimEnd(']')
$listenIsLoopback = $listenHost -ieq "localhost"
# $listenAddress 接收 TryParse 成功后的 IP 地址对象。
$listenAddress = $null
if ([System.Net.IPAddress]::TryParse($hostAddress, [ref]$listenAddress) -and
    [System.Net.IPAddress]::IsLoopback($listenAddress)) {
    $listenIsLoopback = $true
}
# $isHttpListener 标识是否使用 HTTP，以便只对明文监听应用风险检查。
$isHttpListener = $listenScheme -eq "http"
if ($isHttpListener -and -not $listenIsLoopback -and -not $AllowInsecureHttp) {
    throw "非回环 HTTP 监听会明文传输密码和会话 Cookie。请配置 HTTPS，或显式传入 -AllowInsecureHttp 接受此风险。"
}
if ($AllowInsecureHttp -and -not $isHttpListener) {
    throw "-AllowInsecureHttp 仅适用于 HTTP 监听地址。"
}

# $knownProxyValues 展开逗号分隔或数组形式的代理输入并去除空白项。
$knownProxyValues = @(
    $KnownProxies |
        ForEach-Object { $_ -split ',' } |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_.Length -gt 0 })
foreach ($knownProxy in $knownProxyValues) {
    # $knownProxyAddress 是当前代理 IP 解析后的地址对象；无法解析时立即拒绝配置。
    $knownProxyAddress = $null
    if (-not [System.Net.IPAddress]::TryParse($knownProxy, [ref]$knownProxyAddress)) {
        throw "转发代理地址「$knownProxy」无效；-KnownProxies 只接受 IP 地址。"
    }
}

if ([string]::IsNullOrWhiteSpace($SourceDirectory) -or -not (Test-Path -LiteralPath $SourceDirectory)) {
    throw "找不到发布文件目录：$SourceDirectory"
}
# $sourcePath 是验证过的发布源绝对路径。
$sourcePath = (Resolve-Path -LiteralPath $SourceDirectory).Path
if (-not (Test-Path -LiteralPath (Join-Path $sourcePath "RoomControl.Api.dll"))) {
    throw "发布文件目录缺少 RoomControl.Api.dll：$sourcePath"
}
# $mediaMtxDirectory 指向发布源中必须存在的 MediaMTX 资产目录。
$mediaMtxDirectory = Join-Path $sourcePath "mediamtx"
# $mediaMtxFile 逐一表示部署所需的 MediaMTX 可执行文件、配置和许可证。
foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
    if (-not (Test-Path -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile))) {
        throw "发布文件目录缺少 MediaMTX 文件 $mediaMtxFile：$mediaMtxDirectory"
    }
}

# 框架依赖发布要求目标机已安装运行时；缺失时直接提示，而不是等到启动阶段才失败。
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "未找到 dotnet 命令。请安装 .NET 10 ASP.NET Core 运行时后重试。"
}
# $runtimeList 是目标机 .NET 共享运行时列表，需包含 ASP.NET Core 10。
$runtimeList = & dotnet --list-runtimes
if ($LASTEXITCODE -ne 0 -or -not ($runtimeList -match 'Microsoft\.AspNetCore\.App 10\.')) {
    throw "需要 .NET 10 ASP.NET Core 运行时。请安装后重新运行此安装脚本。"
}

# 部署一旦停止或新建了服务，后续任一步骤失败都要把服务重新拉起来，避免中断后平台一直停着。
$restoreServiceOnFailure = $false
trap {
    # $deploymentError 保存触发 trap 的原始错误，完成必要的服务恢复后再抛出。
    $deploymentError = $_
    if ($restoreServiceOnFailure) {
        # $interruptedService 是失败时重新查询到的服务状态；仅对已停止的服务尝试恢复。
        $interruptedService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($null -ne $interruptedService -and $interruptedService.Status -eq "Stopped") {
            try {
                Start-Service -Name $ServiceName -ErrorAction Stop
                Write-Warning "部署中断，已重新启动 Windows 服务 $ServiceName。"
            }
            catch {
                Write-Warning "部署中断且无法重新启动 Windows 服务 $ServiceName，请手动执行：Start-Service $ServiceName"
            }
        }
    }
    throw $deploymentError
}

# 交互式读取并校验新管理员的首次安装凭据，返回安全凭据对象。
function Read-AdminCredential {
    # 空用户名使用默认值；去除首尾空格以避免创建后难以登录的账号。
    # $adminUsername 是数据库首次创建时要配置的管理员用户名。
    $adminUsername = Read-Host "管理员用户名 [admin]"
    if ([string]::IsNullOrWhiteSpace($adminUsername)) {
        $adminUsername = "admin"
    }
    $adminUsername = $adminUsername.Trim()

    # 密码不回显；仅在数据库首次创建管理员时使用，不写入启动脚本。
    # $password 与 $passwordAgain 分别保存两次不回显的安全字符串输入。
    $password = Read-Host "设置管理员密码（至少 12 个字符）" -AsSecureString
    $passwordAgain = Read-Host "再次输入管理员密码" -AsSecureString
    # $plainPassword 与 $plainPasswordAgain 是仅用于验证的短暂明文副本。
    $plainPassword = (New-Object System.Net.NetworkCredential("", $password)).Password
    $plainPasswordAgain = (New-Object System.Net.NetworkCredential("", $passwordAgain)).Password
    if ($plainPassword.Length -lt 12) {
        throw "管理员密码至少需要 12 个字符。"
    }
    if (-not [string]::Equals($plainPassword, $plainPasswordAgain, [StringComparison]::Ordinal)) {
        throw "两次输入的管理员密码不一致。"
    }
    return [System.Management.Automation.PSCredential]::new($adminUsername, $password)
}

# 从现有启动脚本中提取管理员用户名；缺少可识别配置时返回兼容默认值。
function Get-ExistingAdminUsername {
    # InstallDir 指定要读取的现有程序目录。
    param([string]$InstallDir)

    # $InstallDir 参数是既有程序目录；$startScript 是其中生成的启动脚本路径。
    $startScript = Join-Path $InstallDir "Start-RoomControl.ps1"
    if (-not (Test-Path -LiteralPath $startScript)) {
        return "admin"
    }
    # 旧启动脚本里的用户名用于升级后继续生成脚本；单引号会转义为两个单引号。
    try {
        # $content 保存旧启动脚本全文，供正则提取其管理员用户名配置。
        $content = Get-Content -LiteralPath $startScript -Raw -Encoding UTF8
    }
    catch {
        return "admin"
    }
    # $match 捕获 Authentication__AdminUser 环境变量赋值中的 PowerShell 单引号字符串。
    $match = [regex]::Match(
        $content,
        "Authentication__AdminUser\s*=\s*'((?:[^']|'')*)'")
    if (-not $match.Success) {
        return "admin"
    }
    return $match.Groups[1].Value.Replace("''", "'")
}

# 数据库已存在视为升级安装：沿用现有管理员，不再交互输入凭据。
# $databasePath 是目标 SQLite 数据库路径；$hasExistingDatabase 标记该路径是否已有数据库文件。
$databasePath = Join-Path $DataDir "roomcontrol.db"
$hasExistingDatabase = Test-Path -LiteralPath $databasePath
if ($hasExistingDatabase) {
    # $adminUsername 从既有启动脚本恢复；升级不重新创建管理员且不需明文密码。
    $adminUsername = Get-ExistingAdminUsername -InstallDir $InstallDir
    $plainPassword = $null
    Write-Host "检测到已有数据库，本次为升级安装，将沿用现有管理员账号与密码。"
}
else {
    if ($null -eq $Credential) {
        # 未由调用方提供安全凭据时，$Credential 接收交互式校验得到的凭据对象。
        $Credential = Read-AdminCredential
    }
    # $adminUsername 和 $plainPassword 分别用于首次建库的管理员用户名与短暂环境变量值。
    $adminUsername = $Credential.UserName
    $plainPassword = $Credential.GetNetworkCredential().Password
    if ($plainPassword.Length -lt 12) {
        throw "管理员密码至少需要 12 个字符。"
    }
}

# $logDirectory 是数据目录下的日志子目录，需与程序目录和数据目录一并创建。
$logDirectory = Join-Path $DataDir "logs"
# 先创建目标目录，确保后续复制与日志重定向有可写位置。
New-Item -ItemType Directory -Force -Path $InstallDir, $DataDir, $logDirectory | Out-Null
# $dataPath 是规范化后的数据目录路径，用于 ACL 设置及数据库相关文件定位。
$dataPath = [System.IO.Path]::GetFullPath($DataDir).TrimEnd('\')
# 拒绝磁盘根目录，避免 ACL 命令意外作用于整块磁盘。
if ($dataPath -eq [System.IO.Path]::GetPathRoot($dataPath).TrimEnd('\')) {
    throw "数据目录不能设置为磁盘根目录。"
}
# SQLite 文件包含账号哈希和站点数据，仅允许当前用户、SYSTEM 与本机管理员访问。
# 只对目录设置可继承规则：对文件同样附带 (OI)(CI) 会使其丢失权限，升级后数据库无法读取。
# $currentUser 是当前 Windows 用户的账户名，作为数据目录及用户配置文件 ACL 主体。
$currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
& icacls.exe $dataPath /inheritance:r /grant:r `
    "$($currentUser):(OI)(CI)F" `
    "*S-1-5-18:(OI)(CI)F" `
    "*S-1-5-32-544:(OI)(CI)F" /C | Out-Null
if ($LASTEXITCODE -ne 0) { throw "无法限制 SQLite 数据目录的访问权限。" }

# 已有数据库与日志改为继承目录规则，修复旧安装残留的受限权限。
if (Get-ChildItem -LiteralPath $dataPath -Force -ErrorAction SilentlyContinue) {
    & icacls.exe (Join-Path $dataPath "*") /reset /T /C | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "无法修复 SQLite 数据目录的访问权限。" }
}

# $installPath 是规范化后的程序安装目录路径。
$installPath = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
# $mediaMtxConfigPath 是需要在升级期间保留并由生产配置引用的 MediaMTX YAML 文件路径。
$mediaMtxConfigPath = Join-Path $dataPath "mediamtx.yml"
if (-not (Test-Path -LiteralPath $mediaMtxConfigPath)) {
    # $previousMediaMtxConfig 指向旧安装配置；$sourceMediaMtxConfig 是新发布包中的默认配置。
    $previousMediaMtxConfig = Join-Path $installPath "mediamtx\mediamtx.yml"
    $sourceMediaMtxConfig = Join-Path $sourcePath "mediamtx\mediamtx.yml"
    # $configToPreserve 优先选择旧安装配置，若无则采用新发布包模板，避免覆盖已定制配置。
    $configToPreserve = if (Test-Path -LiteralPath $previousMediaMtxConfig) {
        $previousMediaMtxConfig
    }
    else {
        $sourceMediaMtxConfig
    }
    Copy-Item -LiteralPath $configToPreserve -Destination $mediaMtxConfigPath -Force
}
# $mediaMtxConfiguration 是数据目录配置全文；$requiredMediaMtxAuthSettings 列出必须存在的鉴权及管理接口规则。
$mediaMtxConfiguration = Get-Content -LiteralPath $mediaMtxConfigPath -Raw
$requiredMediaMtxAuthSettings = @(
    '(?m)^authMethod:\s*http\s*$',
    '(?m)^authHTTPAddress:\s*https?://\S+/internal/mediamtx/auth\s*$',
    '(?m)^\s*-\s*action:\s*api\s*$',
    '(?m)^\s*-\s*action:\s*metrics\s*$',
    '(?m)^\s*-\s*action:\s*pprof\s*$'
)
if (@($requiredMediaMtxAuthSettings | Where-Object { $mediaMtxConfiguration -notmatch $_ }).Count -gt 0) {
    throw "数据目录中的 MediaMTX 配置缺少 RoomControl 鉴权设置：$mediaMtxConfigPath。请将发布目录 mediamtx\mediamtx.yml 中的 authMethod、authHTTPAddress 和 authHTTPExclude 合并到该配置后重试；现有服务尚未停止。"
}
# 升级前停止服务与占用安装目录的旧进程，避免覆盖正在使用的 DLL。
# $existingService 是按服务名查询到的服务对象；$restartExistingService 记录普通升级结束后是否恢复服务。
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$restartExistingService = $false
if ($null -ne $existingService) {
    if ($existingService.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force
        $existingService.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
        $restartExistingService = -not $InstallAsService
        $restoreServiceOnFailure = $true
    }
    elseif (-not $InstallAsService) {
        $restartExistingService = $true
        $restoreServiceOnFailure = $true
    }
}
# $apiDllPath 用于判断现有目录是否包含可升级的 API，并触发备份。
$apiDllPath = Join-Path $installPath "RoomControl.Api.dll"
Get-CimInstance Win32_Process | Where-Object {
    # $_ 是当前系统进程；只筛选属于本安装目录且非当前安装器自身的 RoomControl 进程。
    $_.Name -in @("dotnet.exe", "RoomControl.Api.exe", "RoomControl.Gateway.Host.exe", "RoomControl.Tray.exe") -and
    $_.ProcessId -ne $PID -and
    $_.CommandLine -like "*$installPath*"
} | ForEach-Object {
    # 再确认进程仍存在后才终止；若终止失败且进程未退出，则使部署中止。
    if (Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue) {
        & (Join-Path $env:SystemRoot "System32\taskkill.exe") /PID $_.ProcessId /T /F | Out-Null
        if ($LASTEXITCODE -ne 0 -and (Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue)) {
            throw "无法停止旧进程（PID $($_.ProcessId)）及其子进程。"
        }
    }
}

# 保存升级前的完整安装目录，供 Rollback-RoomControl.ps1 回滚。
# $rollbackRoot 是程序目录内的上版备份目录。
$rollbackRoot = Join-Path $InstallDir "previous"
if (Test-Path -LiteralPath $apiDllPath) {
    if (Test-Path -LiteralPath $rollbackRoot) {
        Remove-Item -LiteralPath $rollbackRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $rollbackRoot | Out-Null
    try {
        # Get-ChildItem 的 -Exclude 仅在通配路径或 -Recurse 时生效，这里显式过滤备份目录自身。
        Get-ChildItem -LiteralPath $InstallDir -Force |
            Where-Object { $_.Name -ne "previous" } |
            ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $rollbackRoot -Recurse -Force }
        # 只有整套文件复制成功才写标记，回滚脚本据此拒绝使用不完整的备份。
        Set-Content -LiteralPath (Join-Path $rollbackRoot "backup-complete.txt") `
            -Value ("backupAt=" + (Get-Date -Format "o")) -Encoding UTF8
    }
    catch {
        Remove-Item -LiteralPath $rollbackRoot -Recurse -Force -ErrorAction SilentlyContinue
        throw "备份现有安装文件失败，当前安装未被替换。请关闭占用安装目录的程序后重试：$($_.Exception.Message)"
    }
}

# 发布包内的安装脚本与安装目录不同；同路径重复安装时跳过复制自身。
if (-not [string]::Equals($sourcePath.TrimEnd('\'), $installPath, [StringComparison]::OrdinalIgnoreCase)) {
    # 网页资源带内容哈希，先移除旧 wwwroot 避免升级后残留过期文件。
    $webRoot = Join-Path $InstallDir "wwwroot"
    if (Test-Path -LiteralPath $webRoot) {
        Remove-Item -LiteralPath $webRoot -Recurse -Force
    }
    Copy-Item -Path (Join-Path $sourcePath "*") -Destination $InstallDir -Recurse -Force
}

# 托盘配置的安装目录、数据目录与监听设置以本次部署参数为准；升级时保留自启动偏好。
# $trayPath 是托盘可执行文件路径；$launcherConfigPath 是对应的 JSON 用户设置文件路径。
$trayPath = Join-Path $InstallDir "RoomControl.Tray.exe"
$launcherConfigPath = Join-Path $installPath "RoomControl.Tray.json"
$existingLauncher = $null
if ($hasExistingDatabase -and (Test-Path -LiteralPath $launcherConfigPath)) {
    try {
        # $candidateLauncher 是解析出的旧托盘配置；只有程序和数据路径都匹配才沿用。
        $candidateLauncher = Get-Content -LiteralPath $launcherConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($candidateLauncher.installDir -eq $installPath -and $candidateLauncher.dataDir -eq $dataPath) {
            $existingLauncher = $candidateLauncher
        }
    }
    catch {
        Write-Warning "现有托盘配置无法解析：$launcherConfigPath"
    }
}

# $autoStartWithWindows 和 $startPlatformOnTrayLaunch 保存托盘的开机启动与启动 API 偏好。
$autoStartWithWindows = $false
$startPlatformOnTrayLaunch = $true
if ($null -ne $existingLauncher) {
    if ($null -ne $existingLauncher.PSObject.Properties['autoStartWithWindows']) {
        $autoStartWithWindows = [bool]$existingLauncher.autoStartWithWindows
    }
    if ($null -ne $existingLauncher.PSObject.Properties['startPlatformOnTrayLaunch']) {
        $startPlatformOnTrayLaunch = [bool]$existingLauncher.startPlatformOnTrayLaunch
    }
}
# 服务模式由 Windows 服务负责 API 生命周期，托盘只做监控，避免重复启动触发单实例保护。
if ($InstallAsService) {
    $startPlatformOnTrayLaunch = $false
}

# $launcherConfig 是写入托盘 JSON 的有序设置对象，路径、监听地址和自启动值由本次部署确定。
$launcherConfig = [ordered]@{
    installDir                = $installPath
    dataDir                   = $dataPath
    port                      = $listenPort
    listenHost                = $listenHost
    autoStartWithWindows      = $autoStartWithWindows
    startPlatformOnTrayLaunch = $startPlatformOnTrayLaunch
}
if ($null -ne $existingLauncher -and $null -ne $existingLauncher.PSObject.Properties['recordingRoot']) {
    # 升级时将旧配置中的 recordingRoot 原样纳入托盘设置，以保留用户选择。
    $launcherConfig.recordingRoot = $existingLauncher.recordingRoot
}

# 创建所有用户可见的开始菜单快捷方式；安装进程是提权的，不能直接启动托盘程序。
# $startMenuPath 保存快捷方式位置；$startMenuDirectory 是其所有用户开始菜单目录。
$startMenuPath = $null
if (Test-Path -LiteralPath $trayPath) {
    $startMenuDirectory = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\RoomControl"
    New-Item -ItemType Directory -Force -Path $startMenuDirectory | Out-Null
    $startMenuPath = Join-Path $startMenuDirectory "RoomControl 管理器.lnk"
    # $shell 是 Windows Script Host 自动化对象；$shortcut 是新建的开始菜单快捷方式对象。
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($startMenuPath)
    $shortcut.TargetPath = $trayPath
    $shortcut.WorkingDirectory = $InstallDir
    $shortcut.Description = "启动 RoomControl 管理器"
    $shortcut.Save()
}

# 首次安装时用一次性进程建库并创建管理员；密码只存在于安装进程环境变量中，不写入磁盘。
if (-not $hasExistingDatabase) {
    Write-Host "正在初始化数据库并创建管理员..."
    # 将首次初始化所需的 Production 环境、数据库、密钥、日志及管理员凭据仅设置到当前进程环境。
    $env:ASPNETCORE_ENVIRONMENT = "Production"
    $env:ConnectionStrings__RoomControl = "Data Source=$databasePath"
    $env:DataProtection__KeysPath = Join-Path $DataDir "keys"
    $env:Diagnostics__LogDirectory = Join-Path $DataDir "logs"
    $env:Authentication__AdminUser = $adminUsername
    $env:Authentication__AdminPassword = $plainPassword
    try {
        & dotnet (Join-Path $InstallDir "RoomControl.Api.dll") --init-database
        if ($LASTEXITCODE -ne 0) { throw "数据库初始化失败。" }
    }
    finally {
        Remove-Item Env:\Authentication__AdminPassword -ErrorAction SilentlyContinue
    }
}

# 生产环境配置必须落盘，供 Windows 服务、启动脚本和托盘启动的 API 共用。
# $productionSettingsPath 是持久化生产配置的目标 JSON 路径；$siteTimeZone 是将写入配置的站点时区。
$productionSettingsPath = Join-Path $InstallDir "appsettings.Production.json"
$siteTimeZone = $TimeZoneId
# 下列布尔值是本次部署传入的 HTTPS/明文 HTTP 选项，稍后可能由现有配置继承。
$requireHttpsValue = [bool]$RequireHttps
$allowInsecureHttpValue = [bool]$AllowInsecureHttp
# $currentSettings 保存已有生产配置对象，未读取或读取失败时为空。
$currentSettings = $null
# 允许逗号分隔或多值数组两种写法，避免把 "https://a,https://b" 当成一个来源。
# $allowedOriginValues 将允许来源参数拆分、裁剪并移除空项。
$allowedOriginValues = @(
    $AllowedOrigins |
        ForEach-Object { $_ -split ',' } |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_.Length -gt 0 })
# 升级且未显式传参时保留原有安全设置，避免覆盖站点管理员在配置文件里的调整。
if (Test-Path -LiteralPath $productionSettingsPath) {
    try {
        # 读取到的 $currentSettings 用于补齐未显式提供的时区和安全配置。
        $currentSettings = Get-Content -LiteralPath $productionSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([string]::IsNullOrWhiteSpace($siteTimeZone) -and
            $null -ne $currentSettings.PSObject.Properties['Site'] -and
            $null -ne $currentSettings.Site.PSObject.Properties['TimeZoneId']) {
            $siteTimeZone = [string]$currentSettings.Site.TimeZoneId
        }
        if (-not $PSBoundParameters.ContainsKey('RequireHttps') -and
            $null -ne $currentSettings.PSObject.Properties['Authentication'] -and
            $null -ne $currentSettings.Authentication.PSObject.Properties['RequireHttps']) {
            $requireHttpsValue = [bool]$currentSettings.Authentication.RequireHttps
        }
        if ($allowedOriginValues.Count -eq 0 -and
            $null -ne $currentSettings.PSObject.Properties['Security'] -and
            $null -ne $currentSettings.Security.PSObject.Properties['AllowedOrigins']) {
            $allowedOriginValues = @(
                $currentSettings.Security.AllowedOrigins |
                    ForEach-Object { $_ -split ',' } |
                    ForEach-Object { $_.Trim() } |
                    Where-Object { $_.Length -gt 0 })
        }
        if ($knownProxyValues.Count -eq 0 -and
            $null -ne $currentSettings.PSObject.Properties['ForwardedHeaders'] -and
            $null -ne $currentSettings.ForwardedHeaders -and
            $null -ne $currentSettings.ForwardedHeaders.PSObject.Properties['KnownProxies']) {
            $knownProxyValues = @(
                $currentSettings.ForwardedHeaders.KnownProxies |
                    ForEach-Object { $_ -split ',' } |
                    ForEach-Object { $_.Trim() } |
                    Where-Object { $_.Length -gt 0 })
        }
    }
    catch {
        Write-Warning "现有 appsettings.Production.json 无法解析，将重建：$productionSettingsPath"
    }
}
if ($requireHttpsValue -and $allowInsecureHttpValue) {
    throw "生产配置不能同时启用 RequireHttps 和 AllowInsecureHttp。"
}
# $cameraSettings 是生产配置中的 Camera 子对象，含 MediaMTX 地址和沿用的相机设置。
$cameraSettings = [ordered]@{
    MediaMtxApiUrl = "http://127.0.0.1:9997"
    MediaMtxWebRtcUrl = ""
}
if ($null -ne $currentSettings -and
    $null -ne $currentSettings.PSObject.Properties['Camera'] -and
    $null -ne $currentSettings.Camera) {
    # $property 是现有 Camera 配置的每个属性；复制这些属性以保留站点已有设置。
    foreach ($property in $currentSettings.Camera.PSObject.Properties) {
        $cameraSettings[$property.Name] = $property.Value
    }
}
# $usingDefaultRecordingDir 标记本次是否由部署脚本创建并选用默认录像目录。
$usingDefaultRecordingDir = $false
if (-not $hasExistingDatabase -and [string]::IsNullOrWhiteSpace([string]$cameraSettings.RecordingRoot) -and
    ($null -eq $currentSettings -or $null -eq $currentSettings.PSObject.Properties['RecordingStorage'] -or
        [string]::IsNullOrWhiteSpace([string]$currentSettings.RecordingStorage.Root))) {
    # $recordingDirectoryExisted 区分已有目录与新建目录，以决定 ACL 是追加还是重置继承规则。
    $recordingDirectoryExisted = Test-Path -LiteralPath $RecordingDir
    New-Item -ItemType Directory -Force -Path $RecordingDir | Out-Null
    if ($recordingDirectoryExisted) {
        & icacls.exe $RecordingDir /grant "$($currentUser):(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" /C | Out-Null
    }
    else {
        & icacls.exe $RecordingDir /inheritance:r /grant:r `
            "$($currentUser):(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /C | Out-Null
    }
    if ($LASTEXITCODE -ne 0) { throw "无法授予录像目录访问权限：$RecordingDir" }
    $cameraSettings.RecordingRoot = $RecordingDir
    $usingDefaultRecordingDir = $true
}
# 保留已有托盘设置；只在当前部署使用默认录像目录时补全缺失的配置。
if (-not $launcherConfig.Contains('recordingRoot')) {
    $launcherConfig.recordingRoot = ""
    # $usesDefaultRecordingDir 兼顾本次新建默认目录与升级时已有生产设置使用默认路径的情况。
    $usesDefaultRecordingDir = $usingDefaultRecordingDir -or
        ($hasExistingDatabase -and $cameraSettings.RecordingRoot -eq $RecordingDir -and
            ($null -eq $currentSettings -or $null -eq $currentSettings.PSObject.Properties['RecordingStorage'] -or
                [string]::IsNullOrWhiteSpace([string]$currentSettings.RecordingStorage.Root)))
    # $baseRecordingRoot 是基础 appsettings 中可能覆盖默认录像目录的值。
    $baseRecordingRoot = ""
    # $baseSettingsPath 指向非生产基础配置文件，必要时读取以避免托盘覆盖其中的录像路径。
    $baseSettingsPath = Join-Path $installPath "appsettings.json"
    if ($usesDefaultRecordingDir -and (Test-Path -LiteralPath $baseSettingsPath)) {
        try {
            # $baseSettings 是解析后的基础配置对象。
            $baseSettings = Get-Content -LiteralPath $baseSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $baseSettings.RecordingStorage) {
                $baseRecordingRoot = [string]$baseSettings.RecordingStorage.Root
            }
        }
        catch {
            Write-Warning "无法读取应用默认录像配置，托盘将沿用部署配置：$baseSettingsPath"
            # 非法基础配置时用非空哨兵阻止自动写入默认录像路径。
            $baseRecordingRoot = "configured"
        }
    }
    if ($usesDefaultRecordingDir -and
        [string]::IsNullOrWhiteSpace($baseRecordingRoot) -and
        [string]::IsNullOrWhiteSpace($env:RecordingStorage__Root) -and
        [string]::IsNullOrWhiteSpace($env:Camera__RecordingRoot)) {
        $launcherConfig.recordingRoot = $RecordingDir
    }
}
# $launcherJson 是托盘设置对象的 JSON 文本，以无 BOM UTF-8 写入配置文件。
$launcherJson = $launcherConfig | ConvertTo-Json
[System.IO.File]::WriteAllText(
    $launcherConfigPath,
    $launcherJson,
    (New-Object System.Text.UTF8Encoding($false)))
& icacls.exe $launcherConfigPath /grant "$($currentUser):(W)" /C | Out-Null
if ($LASTEXITCODE -ne 0) { throw "无法授予当前用户托盘配置文件写入权限：$launcherConfigPath" }

# $mediaMtxSettings 是生产 Camera 配置中的 MediaMtx 子对象，默认启用并指向持久化配置文件。
$mediaMtxSettings = [ordered]@{
    Enabled = $true
    ConfigPath = $mediaMtxConfigPath
}
if ($null -ne $currentSettings -and
    $null -ne $currentSettings.PSObject.Properties['Camera'] -and
    $null -ne $currentSettings.Camera -and
    $null -ne $currentSettings.Camera.PSObject.Properties['MediaMtx'] -and
    $null -ne $currentSettings.Camera.MediaMtx) {
    # $property 是已有 MediaMtx 子配置的属性；复制以保留站点自定义参数。
    foreach ($property in $currentSettings.Camera.MediaMtx.PSObject.Properties) {
        $mediaMtxSettings[$property.Name] = $property.Value
    }
}
if ([string]::IsNullOrWhiteSpace([string]$mediaMtxSettings.ConfigPath)) {
    $mediaMtxSettings.ConfigPath = $mediaMtxConfigPath
}
$cameraSettings.MediaMtx = $mediaMtxSettings
if ($InstallAsService) {
    # 服务模式写出一份受控的完整配置；$productionSettings 是其有序根对象。
    $productionSettings = [ordered]@{
        ConnectionStrings = [ordered]@{ RoomControl = "Data Source=$databasePath" }
        Authentication    = [ordered]@{
            AdminUser = $adminUsername
            AdminPassword = ""
            RequireHttps = $requireHttpsValue
            AllowInsecureHttp = $allowInsecureHttpValue
        }
        Security          = [ordered]@{ AllowedOrigins = $allowedOriginValues }
        ForwardedHeaders  = [ordered]@{ KnownProxies = $knownProxyValues }
        DataProtection    = [ordered]@{ KeysPath = (Join-Path $DataDir "keys") }
        Diagnostics       = [ordered]@{ LogDirectory = (Join-Path $DataDir "logs") }
        Backup            = [ordered]@{ Directory = (Join-Path $DataDir "backups"); RetentionCount = 14 }
        Site              = [ordered]@{ TimeZoneId = $siteTimeZone }
        Camera            = $cameraSettings
    }
    if ($null -ne $currentSettings -and $null -ne $currentSettings.PSObject.Properties['RecordingStorage']) {
        # 沿用现有 RecordingStorage 配置，避免服务部署清除站点自定义录像路径。
        $productionSettings.RecordingStorage = $currentSettings.RecordingStorage
    }
}
else {
    # 非服务模式从旧配置复制根级属性，再逐项覆盖安装器负责的安全与相机配置。
    $productionSettings = [ordered]@{}
    if ($null -ne $currentSettings) {
        # $property 遍历当前生产配置根对象，保留此安装器不管理的现有设置。
        foreach ($property in $currentSettings.PSObject.Properties) {
            $productionSettings[$property.Name] = $property.Value
        }
    }

    # $authenticationSettings、$securitySettings 和 $forwardedHeadersSettings 分别合并认证、来源及代理配置。
    $authenticationSettings = [ordered]@{}
    if ($null -ne $currentSettings -and
        $null -ne $currentSettings.PSObject.Properties['Authentication'] -and
        $null -ne $currentSettings.Authentication) {
        # $property 是旧 Authentication 配置中的每个字段，逐项保留后更新受安装器管理的字段。
        foreach ($property in $currentSettings.Authentication.PSObject.Properties) {
            $authenticationSettings[$property.Name] = $property.Value
        }
    }
    $authenticationSettings.AdminUser = $adminUsername
    $authenticationSettings.AdminPassword = ""
    $authenticationSettings.RequireHttps = $requireHttpsValue
    $authenticationSettings.AllowInsecureHttp = $allowInsecureHttpValue
    $productionSettings.Authentication = $authenticationSettings

    $securitySettings = [ordered]@{}
    if ($null -ne $currentSettings -and
        $null -ne $currentSettings.PSObject.Properties['Security'] -and
        $null -ne $currentSettings.Security) {
        # $property 是已有 Security 配置字段；保留其它设置并更新允许来源列表。
        foreach ($property in $currentSettings.Security.PSObject.Properties) {
            $securitySettings[$property.Name] = $property.Value
        }
    }
    $securitySettings.AllowedOrigins = $allowedOriginValues
    $productionSettings.Security = $securitySettings

    $forwardedHeadersSettings = [ordered]@{}
    if ($null -ne $currentSettings -and
        $null -ne $currentSettings.PSObject.Properties['ForwardedHeaders'] -and
        $null -ne $currentSettings.ForwardedHeaders) {
        # $property 是已有 ForwardedHeaders 配置字段；保留其它设置并更新受信代理列表。
        foreach ($property in $currentSettings.ForwardedHeaders.PSObject.Properties) {
            $forwardedHeadersSettings[$property.Name] = $property.Value
        }
    }
    $forwardedHeadersSettings.KnownProxies = $knownProxyValues
    $productionSettings.ForwardedHeaders = $forwardedHeadersSettings
    $productionSettings.Camera = $cameraSettings
}
# 写入完整生产设置；服务模式使用上方新建的配置对象，控制台模式保留已有未管理字段。
[System.IO.File]::WriteAllText(
    $productionSettingsPath,
    ($productionSettings | ConvertTo-Json -Depth 5),
    (New-Object System.Text.UTF8Encoding($false)))

# 生成回滚脚本：恢复上一次安装文件并重启服务；数据库结构不随文件回滚。
# $rollbackScript 是回滚脚本目标路径；$quotedServiceName 是已转义为单引号字符串安全形式的服务名。
$rollbackScript = Join-Path $InstallDir "Rollback-RoomControl.ps1"
$quotedServiceName = $ServiceName.Replace("'", "''")
# $rollbackContent 保存待写入回滚脚本的源代码文本。
$rollbackContent = @"
# `$ErrorActionPreference 确保回滚任一步骤失败时停止执行。
`$ErrorActionPreference = "Stop"
# `$installDir 是生成脚本所在安装目录；`$previous 和 `$marker 分别定位上版备份目录及其完整性标记。
`$installDir = `$PSScriptRoot
`$previous = Join-Path `$installDir "previous"
`$marker = Join-Path `$previous "backup-complete.txt"
if (-not (Test-Path -LiteralPath `$marker)) { throw "没有完整的升级备份，无法自动回滚：`$previous" }
# `$service 是安装脚本要恢复的 Windows 服务对象；服务名由生成脚本时转义后内嵌。
`$service = Get-Service -Name '$quotedServiceName' -ErrorAction SilentlyContinue
if (`$null -ne `$service -and `$service.Status -ne "Stopped") {
    Stop-Service -Name '$quotedServiceName' -Force
    `$service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
}
Get-CimInstance Win32_Process | Where-Object {
    # `$_ 是当前 Windows 进程对象；仅匹配本安装目录下的 API 或托盘进程。
    `$_.Name -in @("dotnet.exe", "RoomControl.Api.exe", "RoomControl.Gateway.Host.exe", "RoomControl.Tray.exe") -and
    `$_.CommandLine -like "*`$installDir*"
} | ForEach-Object {
    if (Get-Process -Id `$_.ProcessId -ErrorAction SilentlyContinue) {
        & (Join-Path `$env:SystemRoot "System32\taskkill.exe") /PID `$_.ProcessId /T /F | Out-Null
        if (`$LASTEXITCODE -ne 0 -and (Get-Process -Id `$_.ProcessId -ErrorAction SilentlyContinue)) {
            throw "无法停止旧进程（PID `$(`$_.ProcessId)）及其子进程。"
        }
    }
}

# 记录备份中的文件，用于清理上一版不存在的程序文件；配置文件与脚本一律保留。
# `$backedUp 记录备份中每个相对文件路径；`$previousPrefix 用于排除备份目录本身。
`$backedUp = @{}
# `$_ 是当前遍历到的备份文件对象，其相对路径作为 `$backedUp 的键。
Get-ChildItem -LiteralPath `$previous -Recurse -File -Force | ForEach-Object {
    `$backedUp[`$_.FullName.Substring(`$previous.Length + 1)] = `$true
}
`$previousPrefix = `$previous.TrimEnd('\') + '\'
# `$_ 是当前安装目录文件对象；按备份清单及配置/脚本例外项筛选应清理的文件。
Get-ChildItem -LiteralPath `$installDir -Recurse -File -Force | Where-Object {
    -not `$_.FullName.StartsWith(`$previousPrefix, [StringComparison]::OrdinalIgnoreCase) -and
    `$_.Extension -notin @(".config", ".ps1") -and
    `$_.Name -notlike "appsettings*.json" -and
    -not `$backedUp.ContainsKey(`$_.FullName.Substring(`$installDir.TrimEnd('\').Length + 1))
} | ForEach-Object { Remove-Item -LiteralPath `$_.FullName -Force }

Copy-Item -Path (Join-Path `$previous "*") -Destination `$installDir -Recurse -Force
# 备份只能回滚一次，避免覆盖之后的正常升级。
Remove-Item -LiteralPath `$marker -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path `$installDir "backup-complete.txt") -Force -ErrorAction SilentlyContinue
if (`$null -ne `$service) { Start-Service -Name '$quotedServiceName' }
Write-Host "已回滚到上一版本安装文件。数据库结构未回滚；如升级已迁移数据库，请从 backups 目录恢复对应备份。"
"@
Set-Content -Path $rollbackScript -Value $rollbackContent -Encoding UTF8

if ($InstallAsService) {
    # $serviceExe 是服务宿主可执行文件；服务模式发布必须包含该原生启动入口。
    $serviceExe = Join-Path $InstallDir "RoomControl.Api.exe"
    if (-not (Test-Path -LiteralPath $serviceExe)) {
        throw "服务模式需要 RoomControl.Api.exe，但安装目录中不存在：$serviceExe"
    }
    # 同名服务存在时先删除再重建，确保 binPath 与启动参数跟随本次部署。
    # $existing 是当前同名服务查询结果。
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -ne $existing) {
        if ($existing.Status -ne "Stopped") {
            Stop-Service -Name $ServiceName -Force
            $existing.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
        }
        & sc.exe delete $ServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "无法删除旧的 Windows 服务 $ServiceName。" }
        # SCM 删除是异步的，等待名称真正释放后再创建。
        # $attempt 是最多等待 20 次服务名释放检查的循环计数器。
        for ($attempt = 0; $attempt -lt 20; $attempt++) {
            if ($null -eq (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 500
        }
    }
    # $serviceBinPath 是 SCM 启动命令行；$serviceAccountName 是规范化后的账户名。
    $serviceBinPath = '"' + $serviceExe + '" --urls "' + $ListenUrl + '"'
    $serviceAccountName = $ServiceAccount.Trim()
    if ([string]::IsNullOrWhiteSpace($serviceAccountName)) {
        throw "服务运行账户不能为空。"
    }
    # $serviceAccountSid 将受支持的内置账户映射到 SID，供 ACL 授权及 SYSTEM 判定使用。
    $serviceAccountSid = switch ($serviceAccountName.ToLowerInvariant()) {
        'localsystem' { 'S-1-5-18' }
        'nt authority\localsystem' { 'S-1-5-18' }
        'system' { 'S-1-5-18' }
        'localservice' { 'S-1-5-19' }
        'nt authority\localservice' { 'S-1-5-19' }
        'networkservice' { 'S-1-5-20' }
        'nt authority\networkservice' { 'S-1-5-20' }
        default { $null }
    }
    if ($serviceAccountName.ToLowerInvariant() -in @('localsystem', 'nt authority\localsystem', 'system') -and
        -not $AllowPrivilegedServiceAccount) {
        throw "已拒绝使用高权限 LocalSystem 服务账户；请改用 NT AUTHORITY\LocalService，或显式传入 -AllowPrivilegedServiceAccount。"
    }
    if ($null -eq $serviceAccountSid -and
        -not [string]::IsNullOrWhiteSpace($serviceAccountName)) {
        throw "自定义服务账户需要额外的凭据与 ACL 配置，当前版本仅支持 LocalSystem、LocalService 和 NetworkService。"
    }
    if ($serviceAccountSid -ne 'S-1-5-18') {
        # 数据目录此前只授予当前用户、SYSTEM 与管理员；换成低权限或自定义账户时必须补授权。
        # $grantTarget 是 ACL 命令使用的账户主体，优先使用已解析的 SID。
        $grantTarget = "*$serviceAccountSid"
        & icacls.exe $dataPath /grant:r "$($grantTarget):(OI)(CI)F" /C | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "无法为服务账户 $serviceAccountName 授予数据目录访问权限。"
        }
        if ($usingDefaultRecordingDir -or
            ($hasExistingDatabase -and $cameraSettings.RecordingRoot -eq $RecordingDir -and
                (Test-Path -LiteralPath $RecordingDir))) {
            & icacls.exe $RecordingDir /grant "$($grantTarget):(OI)(CI)F" /C | Out-Null
            if ($LASTEXITCODE -ne 0) {
                throw "无法为服务账户 $serviceAccountName 授予录像目录访问权限。"
            }
        }
    }
    # $createArguments 是传给 sc.exe create 的参数数组，后续可按需追加服务账户对象名。
    $createArguments = @(
        'create', $ServiceName,
        'binPath=', $serviceBinPath,
        'start=', 'auto',
        'DisplayName=', 'RoomControl 教室控制平台')
    if ($serviceAccountSid -ne 'S-1-5-18') {
        $createArguments += @('obj=', $serviceAccountName)
    }
    & sc.exe @createArguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "创建 Windows 服务 $ServiceName 失败。" }
    $restoreServiceOnFailure = $true
    & sc.exe description $ServiceName "RoomControl 教室集中控制平台" | Out-Null
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(30))
    $restoreServiceOnFailure = $false
}
elseif ($restartExistingService) {
    # 普通升级也恢复此前由服务托管的后端。
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(30))
    $restoreServiceOnFailure = $false
}

# $startScript 是启动脚本目标路径；下列转义变量可安全嵌入其单引号 PowerShell 字符串。
$startScript = Join-Path $InstallDir "Start-RoomControl.ps1"
$quotedDataDir = $DataDir.Replace("'", "''")
$quotedListenUrl = $ListenUrl.Replace("'", "''")
$quotedAdminUsername = $adminUsername.Replace("'", "''")
# 生成不含明文密码的重启脚本；数据库已有管理员时，空密码不会重置该账号。
# $startScriptContent 保存生成启动脚本的代码文本。
$startScriptContent = @"
# `$ErrorActionPreference 确保启动脚本遇到错误时停止，而不是继续启动半配置的应用。
`$ErrorActionPreference = "Stop"
# `$service 是同名 Windows 服务对象；如存在则由服务管理器负责启动并提前退出脚本。
`$service = Get-Service -Name '$quotedServiceName' -ErrorAction SilentlyContinue
if (`$null -ne `$service) {
    Start-Service -Name '$quotedServiceName'
    Write-Host "RoomControl Windows 服务已启动。"
    exit 0
}
# `$env:ASPNETCORE_ENVIRONMENT 选择 Production 环境配置。
`$env:ASPNETCORE_ENVIRONMENT = "Production"
# `$env:ConnectionStrings__RoomControl 指向数据目录中的 SQLite 数据库。
`$env:ConnectionStrings__RoomControl = 'Data Source=$quotedDataDir\roomcontrol.db'
# Cookie 与摄像头密码共用 Data Protection 密钥环；放在数据目录内随备份一起保留。
`$env:DataProtection__KeysPath = '$quotedDataDir\keys'
# `$env:Diagnostics__LogDirectory 指定持久日志目录；`$env:Authentication__AdminUser 指定现有管理员名。
`$env:Diagnostics__LogDirectory = '$quotedDataDir\logs'
`$env:Authentication__AdminUser = '$quotedAdminUsername'
# 数据库首次启动时已创建管理员；重启时留空密码，避免把密码保存到磁盘。
`$env:Authentication__AdminPassword = ""
# `$env:ASPNETCORE_URLS 指定 API 监听地址；`$env:Camera__MediaMtx__ConfigPath 指向持久化的媒体服务配置。
`$env:ASPNETCORE_URLS = '$quotedListenUrl'
`$env:Camera__MediaMtx__ConfigPath = '$quotedDataDir\mediamtx.yml'
Set-Location -LiteralPath "`$PSScriptRoot"
& dotnet "`$PSScriptRoot\RoomControl.Api.dll"
"@
Set-Content -Path $startScript -Value $startScriptContent -Encoding UTF8

# 生成停止脚本，终止命令行指向本次安装路径的 dotnet 进程及其子进程。
# $stopScript 是停止脚本目标路径；$stopScriptContent 保存其待写入的 PowerShell 源码文本。
$stopScript = Join-Path $InstallDir "Stop-RoomControl.ps1"
$stopScriptContent = @"
# `$ErrorActionPreference 确保停止脚本遇到错误时停止。
`$ErrorActionPreference = "Stop"
# `$service 是同名服务查询结果；服务存在时通过 SCM 停止并等待服务退出。
`$service = Get-Service -Name '$quotedServiceName' -ErrorAction SilentlyContinue
if (`$null -ne `$service) {
    if (`$service.Status -eq "Stopped") {
        Write-Host "RoomControl Windows 服务当前未运行。"
        exit 0
    }
    Stop-Service -Name '$quotedServiceName' -Force
    `$service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
    Write-Host "RoomControl Windows 服务已停止。"
    exit 0
}
# `$installPath 是已解析的本安装 API DLL 路径。
`$installPath = (Resolve-Path -LiteralPath "`$PSScriptRoot\RoomControl.Api.dll").Path
# 按应用 DLL 路径匹配，避免误停机器上的其他 dotnet 进程。
# `$process 是命令行匹配到的首个 dotnet 进程。
`$process = Get-CimInstance Win32_Process | Where-Object {
    `$_.Name -eq "dotnet.exe" -and `$_.CommandLine -like "*`$installPath*"
} | Select-Object -First 1
if (`$null -eq `$process) {
    Write-Host "RoomControl 当前未运行。"
    exit 0
}
& (Join-Path `$env:SystemRoot "System32\taskkill.exe") /PID `$process.ProcessId /T /F | Out-Null
if (`$LASTEXITCODE -ne 0 -and (Get-Process -Id `$process.ProcessId -ErrorAction SilentlyContinue)) {
    throw "无法停止 RoomControl 进程（PID `$(`$process.ProcessId)）及其子进程。"
}
Write-Host "RoomControl 已停止。"
"@
Set-Content -Path $stopScript -Value $stopScriptContent -Encoding UTF8

# 安装完成后不自动启动 API。用户可通过开始菜单托盘程序，或直接运行下方脚本手动启动。
Write-Host ""
Write-Host "RoomControl 已安装：$installPath"
Write-Host "SQLite 数据库：$databasePath"
if ($InstallAsService) {
    Write-Host "Windows 服务：$ServiceName（运行账户 $serviceAccountName，随系统自动启动）"
}
Write-Host "启动命令：powershell -ExecutionPolicy Bypass -File `"$startScript`""
Write-Host "停止命令：powershell -ExecutionPolicy Bypass -File `"$stopScript`""
Write-Host "回滚命令：powershell -ExecutionPolicy Bypass -File `"$rollbackScript`""
if ($InstallAsService) {
    Write-Host "生产配置：$productionSettingsPath（站点时区、HTTPS 设置、来源白名单、日志与备份路径）"
    if ($requireHttpsValue) { Write-Host "会话 Cookie：强制 HTTPS（RequireHttps=true）" }
    Write-Host "卸载服务：powershell -ExecutionPolicy Bypass -File `"$($MyInvocation.MyCommand.Path)`" -RemoveService -ServiceName `"$ServiceName`""
}
if ($allowedOriginValues.Count -gt 0) {
    Write-Host "允许的来源：$($allowedOriginValues -join ', ')"
}
if ($knownProxyValues.Count -gt 0) {
    Write-Host "信任的转发代理：$($knownProxyValues -join ', ')"
}
if ($allowInsecureHttpValue) {
    Write-Warning "已启用不安全 HTTP 部署；登录密码与会话 Cookie 可能被网络窃听。"
}
if (Test-Path -LiteralPath $trayPath) {
    Write-Host "托盘程序：$trayPath"
    if ($null -ne $startMenuPath) {
        Write-Host "开始菜单快捷方式：$startMenuPath"
    }
    Write-Host "从开始菜单启动托盘程序后，右键托盘图标可启动、停止、重启平台，并修改端口和安装目录。"
}
else {
    Write-Host "警告：未找到 RoomControl.Tray.exe，托盘管理器未安装。" -ForegroundColor Yellow
}
