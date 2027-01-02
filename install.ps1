param(
    # 应用文件、持久数据和监听地址可按部署环境覆盖。
    # -InstallDir 指定 RoomControl 程序文件的安装路径；空值时由安装路径解析函数询问盘符并采用默认目录。
    [string]$InstallDir = "",
    # -DataDir 指定数据库、密钥、日志和备份等持久数据的路径；空值时使用默认数据目录。
    [string]$DataDir = "",
    # -RecordingDir 指定新安装录像文件的存储路径；空值时使用默认录像目录。
    [string]$RecordingDir = "",
    # -ListenUrl 指定 API 的监听 URL；默认监听所有 IPv4 地址的 HTTP 5000 端口。
    [string]$ListenUrl = "http://0.0.0.0:5000",
    # 注册为 Windows 服务；删除服务时可只运行 -RemoveService。
    # -InstallAsService 要求部署脚本创建并启动 Windows 服务。
    [switch]$InstallAsService,
    # -RemoveService 仅删除指定服务，不重建应用或修改数据。
    [switch]$RemoveService,
    # -ServiceName 是注册、删除 Windows 服务时使用的服务名。
    [string]$ServiceName = "RoomControl",
    # -MediaMode 指定媒体服务模式：Remote（默认）由独立媒体服务进程读写媒体数据库与录像，InProcess 回退到 API 进程内。
    [ValidateSet("Remote", "InProcess")]
    [string]$MediaMode = "Remote",
    # -MediaHostListenUrl 指定独立媒体服务监听地址；仅 Remote 模式使用，HTTP 时只能使用 loopback 地址。
    [string]$MediaHostListenUrl = "http://127.0.0.1:5092",
    # -GatewayMode 指定 CIP 网关模式：Remote（默认）由独立网关进程持有设备连接，InProcess 回退到 API 进程内。
    [ValidateSet("Remote", "InProcess")]
    [string]$GatewayMode = "Remote",
    # -GatewayListenUrl 指定独立 CIP 网关监听地址；仅 Remote 模式使用，HTTP 时只能使用 loopback 地址。
    [string]$GatewayListenUrl = "http://127.0.0.1:5091",
    # -TimeZoneId 指定生产站点的 Windows 时区 ID；空值沿用现有配置或应用默认值。
    [string]$TimeZoneId = "",
    # 反向代理终止 TLS 时强制会话 Cookie 带 Secure，并补充浏览器实际访问的来源。
    # -RequireHttps 要求认证 Cookie 仅通过 HTTPS 发送。
    [switch]$RequireHttps,
    # 明确接受非回环 HTTP 明文传输凭据的风险。
    # -AllowInsecureHttp 显式允许非回环 HTTP 监听；与 -RequireHttps 互斥。
    [switch]$AllowInsecureHttp,
    # -AllowedOrigins 为跨源请求配置允许的来源 URL。
    [string[]]$AllowedOrigins = @(),
    # -KnownProxies 列出可受信任的反向代理 IP 地址。
    [string[]]$KnownProxies = @(),
    # 服务运行账户；默认 NT AUTHORITY\LocalService，避免应用进程继承 SYSTEM 权限。
    # -ServiceAccount 指定受支持的 Windows 服务账户名。
    [string]$ServiceAccount = "NT AUTHORITY\LocalService",
    # 明确接受 LocalSystem 高权限模式；除非显式指定，否则拒绝。
    # -AllowPrivilegedServiceAccount 是使用 LocalSystem 时必须明确给出的授权开关。
    [switch]$AllowPrivilegedServiceAccount,
    # -Help 显示脚本用法并立即退出。
    [switch]$Help
)

if ($Help) {
    @'
RoomControl 源码安装脚本

用法：
  .\install.ps1 [参数]

常用参数：
  -Help                 显示此帮助并退出
  -InstallDir <路径>    程序安装目录（默认：所选盘符\RoomControl\Program）
  -DataDir <路径>       数据目录（默认：所选盘符\RoomControl\Data）
  -RecordingDir <路径>  新安装的录像目录（默认：所选盘符\RoomControl\Recordings）
  -ListenUrl <URL>      API 监听地址（默认：http://0.0.0.0:5000）
  -InstallAsService     将 API 注册为 Windows 服务
  -RemoveService        停止并删除 Windows 服务，不改动程序和数据文件
  -ServiceName <名称>   Windows 服务名称（默认：RoomControl）
  -MediaMode <模式>     媒体服务模式：Remote（默认，独立媒体服务进程）或 InProcess
  -MediaHostListenUrl <URL> 独立媒体服务监听地址（默认：http://127.0.0.1:5092）
  -GatewayMode <模式>   CIP 网关模式：Remote（默认，独立网关进程）或 InProcess
  -GatewayListenUrl <URL> 独立 CIP 网关监听地址（默认：http://127.0.0.1:5091）
  -TimeZoneId <ID>      站点时区，例如 China Standard Time
  -RequireHttps         强制会话 Cookie 使用 Secure
  -AllowInsecureHttp    允许非回环 HTTP 明文传输凭据
  -AllowedOrigins <URL> 允许的来源，可传入多个值
  -KnownProxies <IP>    信任的反向代理 IP，可传入多个值
  -ServiceAccount <账户> 服务运行账户（默认：NT AUTHORITY\LocalService）
  -AllowPrivilegedServiceAccount 明确允许使用 LocalSystem

示例：
  .\install.ps1 -AllowInsecureHttp
  .\install.ps1 -InstallAsService -RequireHttps -TimeZoneId "China Standard Time"
  .\install.ps1 -RemoveService
'@
    return
}

# 任何非零错误都终止安装，避免失败后继续启动不完整的发布目录。
$ErrorActionPreference = "Stop"
# 避免编译完成后才发现互相冲突的传输安全选项。
if ($RequireHttps -and $AllowInsecureHttp) {
    throw "-RequireHttps 与 -AllowInsecureHttp 不能同时使用。"
}
# 使用脚本所在目录定位项目文件，因此可从任意当前目录调用本脚本。
# $repositoryRoot 是源码仓库根目录的绝对路径。
$repositoryRoot = $PSScriptRoot
# $apiProject 和 $trayProject 分别保存 API 与托盘程序的 .NET 项目文件路径。
$apiProject = Join-Path $repositoryRoot "backend\RoomControl.Api\RoomControl.Api.csproj"
$gatewayProject = Join-Path $repositoryRoot "backend\RoomControl.Gateway.Host\RoomControl.Gateway.Host.csproj"
$mediaHostProject = Join-Path $repositoryRoot "backend\RoomControl.Media.Host\RoomControl.Media.Host.csproj"
$realtimeHostProject = Join-Path $repositoryRoot "backend\RoomControl.Realtime.Host\RoomControl.Realtime.Host.csproj"
$schedulerHostProject = Join-Path $repositoryRoot "backend\RoomControl.Scheduler.Host\RoomControl.Scheduler.Host.csproj"
$trayProject = Join-Path $repositoryRoot "backend\RoomControl.Tray\RoomControl.Tray.csproj"
# $webDirectory 是前端项目目录；$deployScript 是负责安装文件与应用配置的部署脚本。
$webDirectory = Join-Path $repositoryRoot "web"
$deployScript = Join-Path $repositoryRoot "scripts\Deploy-RoomControl.ps1"
# $mediaMtxDirectory 指向仓库内随安装发布的 MediaMTX 文件。
$mediaMtxDirectory = Join-Path $repositoryRoot "backend\RoomControl.Api\mediamtx"
# $buildRequirements 和 $installPathsScript 分别提供构建前置条件检查与安装路径解析。
$buildRequirements = Join-Path $repositoryRoot "scripts\BuildRequirements.ps1"
$installPathsScript = Join-Path $repositoryRoot "scripts\InstallPaths.ps1"
# $principal 表示当前 Windows 身份，用于判断是否具有管理员权限。
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
# 部署时需要设置数据目录 ACL，因此在构建前先检查权限。
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "请以管理员身份运行 PowerShell，再执行此安装脚本。"
}

# 缺少任一项目文件通常表示脚本不是从仓库根目录执行。
if (-not (Test-Path $apiProject) -or -not (Test-Path $gatewayProject) -or
    -not (Test-Path $mediaHostProject) -or -not (Test-Path $realtimeHostProject) -or
    -not (Test-Path $schedulerHostProject) -or -not (Test-Path $trayProject) -or -not (Test-Path $webDirectory) -or
    -not (Test-Path $deployScript) -or -not (Test-Path $buildRequirements) -or -not (Test-Path $installPathsScript)) {
    throw "请从项目根目录运行 install.ps1。"
}

# 仅卸载服务时无需重新构建或输入管理员凭据。
if ($RemoveService) {
    & $deployScript -RemoveService -ServiceName $ServiceName
    exit
}

. $installPathsScript
$paths = Get-RoomControlInstallPaths -InstallDir $InstallDir -DataDir $DataDir -RecordingDir $RecordingDir
# $paths 包含解析出的程序、数据和录像目录；下列赋值将结果用于后续构建与部署参数。
$InstallDir = $paths.InstallDir
$DataDir = $paths.DataDir
$RecordingDir = $paths.RecordingDir

. $buildRequirements
# $mediaMtxFile 逐一表示安装必须具备的可执行文件、配置模板和许可证文件名。
foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
    if (-not (Test-Path -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile))) {
        throw "本地缺少 MediaMTX 文件：$(Join-Path $mediaMtxDirectory $mediaMtxFile)。请先将 MediaMTX 文件放入该目录后重试；安装过程不会联网下载。"
    }
}
Assert-MediaMtxAuthConfiguration -ConfigPath (Join-Path $mediaMtxDirectory "mediamtx.yml")
# $mediaMtxVersion 是本地 MediaMTX 可执行文件的产品版本，用于确认与当前配置兼容。
$mediaMtxVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo(
    (Join-Path $mediaMtxDirectory "mediamtx.exe")).ProductVersion
if ($mediaMtxVersion -notmatch "(?<!\d)v?1\.23\.0(?!\d)") {
    throw "本地 MediaMTX 版本不正确，要求 1.23.0，实际版本：$mediaMtxVersion。"
}

Assert-BuildRequirements

# 数据库已存在视为升级安装：沿用现有账号与密码，不再提示凭据。
# $databasePath 是目标数据库路径；$isUpgrade 用于区分新安装与保留账号的升级安装。
$databasePath = Join-Path $DataDir "roomcontrol.db"
$isUpgrade = Test-Path -LiteralPath $databasePath
# $credential 在首次安装时保存安全凭据对象，升级安装时保持为空。
$credential = $null
if ($isUpgrade) {
    Write-Host "检测到已有数据库，本次为升级安装，将沿用现有管理员账号与密码。"
}
else {
    # 空用户名使用默认值；去除首尾空格以避免创建后难以登录的账号。
    # $adminUsername 是首次安装创建管理员所用的用户名。
    $adminUsername = Read-Host "管理员用户名 [admin]"
    if ([string]::IsNullOrWhiteSpace($adminUsername)) {
        $adminUsername = "admin"
    }
    $adminUsername = $adminUsername.Trim()

    # 密码不回显；构建前完成校验，避免长时间构建后才发现输入无效。
    # $password 与 $passwordAgain 分别接收两次安全字符串输入。
    $password = Read-Host "设置管理员密码（至少 12 个字符）" -AsSecureString
    $passwordAgain = Read-Host "再次输入管理员密码" -AsSecureString
    # $plainPassword 和 $plainPasswordAgain 是仅用于长度及一致性校验的短暂明文副本。
    $plainPassword = (New-Object System.Net.NetworkCredential("", $password)).Password
    $plainPasswordAgain = (New-Object System.Net.NetworkCredential("", $passwordAgain)).Password
    if ($plainPassword.Length -lt 12) {
        throw "管理员密码至少需要 12 个字符。"
    }
    if (-not [string]::Equals($plainPassword, $plainPasswordAgain, [StringComparison]::Ordinal)) {
        throw "两次输入的管理员密码不一致。"
    }
    # 凭据以 PSCredential 传给部署脚本，明文密码只在安装进程中短暂存在。
    # $credential 把用户名与安全字符串封装为部署脚本可接收的凭据对象。
    $credential = [System.Management.Automation.PSCredential]::new($adminUsername, $password)
    $plainPassword = $null
    $plainPasswordAgain = $null
}

# 发布暂存目录按当前进程 PID 命名，避免与并发安装冲突。
# $publishDirectory 暂存前后端构建产物，部署结束后由 finally 清理。
$publishDirectory = Join-Path $env:TEMP "RoomControl-publish-$PID"
try {
    # npm 命令需要在 web 目录执行；内层 finally 保证失败时也恢复原工作目录。
    Push-Location $webDirectory
    try {
        # 用锁文件还原依赖，确保构建结果与仓库依赖版本一致。
        Write-Host "正在安装前端依赖并构建网页..."
        & npm ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci 执行失败。" }
        & npm run build
        if ($LASTEXITCODE -ne 0) { throw "前端构建失败。" }
    }
    finally {
        Pop-Location
    }

    # 先输出到暂存目录，成功后再交给部署脚本复制到安装目录。
    Write-Host "正在发布后端..."
    & dotnet publish $apiProject -c Release -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw "后端发布失败。" }

    # 独立 CIP 网关默认启用，部署脚本会配置并托管该进程。
    Write-Host "正在发布独立 CIP 网关..."
    $gatewayPublishDirectory = Join-Path $publishDirectory "gateway"
    New-Item -ItemType Directory -Force -Path $gatewayPublishDirectory | Out-Null
    & dotnet publish $gatewayProject -c Release -o $gatewayPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立 CIP 网关发布失败。" }

    # 独立媒体服务默认启用，负责媒体数据库与录像读写，部署脚本会配置并托管该进程。
    Write-Host "正在发布独立媒体服务..."
    $mediaHostPublishDirectory = Join-Path $publishDirectory "mediahost"
    New-Item -ItemType Directory -Force -Path $mediaHostPublishDirectory | Out-Null
    & dotnet publish $mediaHostProject -c Release -o $mediaHostPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立媒体服务发布失败。" }

    Write-Host "正在发布独立实时宿主..."
    $realtimeHostPublishDirectory = Join-Path $publishDirectory "realtimehost"
    New-Item -ItemType Directory -Force -Path $realtimeHostPublishDirectory | Out-Null
    & dotnet publish $realtimeHostProject -c Release -o $realtimeHostPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立实时宿主发布失败。" }

    Write-Host "正在发布独立调度宿主..."
    $schedulerHostPublishDirectory = Join-Path $publishDirectory "schedulerhost"
    New-Item -ItemType Directory -Force -Path $schedulerHostPublishDirectory | Out-Null
    & dotnet publish $schedulerHostProject -c Release -o $schedulerHostPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立调度宿主发布失败。" }

    # 托盘程序与 API 部署在同一目录，供开始菜单快捷方式和托盘发现平台进程使用。
    Write-Host "正在发布托盘管理器..."
    & dotnet publish $trayProject -c Release -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw "托盘管理器发布失败。" }

    Write-Host "正在复制本地 MediaMTX 文件..."
    # $mediaMtxPublishDirectory 是暂存发布目录中的 MediaMTX 子目录。
    $mediaMtxPublishDirectory = Join-Path $publishDirectory "mediamtx"
    New-Item -ItemType Directory -Force -Path $mediaMtxPublishDirectory | Out-Null
    # $mediaMtxFile 逐一表示需要复制到发布目录的 MediaMTX 资产文件。
    foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
        Copy-Item -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile) `
            -Destination $mediaMtxPublishDirectory -Force
    }

    # 将前端静态文件放入 API 的 wwwroot，由同一进程提供网页、API 和实时通道。
    # $webRoot 是发布目录内由 API 提供服务的前端静态资源目录。
    $webRoot = Join-Path $publishDirectory "wwwroot"
    New-Item -ItemType Directory -Force -Path $webRoot | Out-Null
    Copy-Item -Path (Join-Path $webDirectory "dist\*") -Destination $webRoot -Recurse -Force

    # $deployArgs 汇集本次安装的路径、监听、安全选项与服务配置，以命名参数传给部署脚本。
    $deployArgs = @{
        SourceDirectory = $publishDirectory
        InstallDir      = $InstallDir
        DataDir         = $DataDir
        RecordingDir    = $RecordingDir
        ListenUrl       = $ListenUrl
        InstallAsService = $InstallAsService
        ServiceName     = $ServiceName
        MediaMode       = $MediaMode
        MediaHostListenUrl = $MediaHostListenUrl
        GatewayMode     = $GatewayMode
        GatewayListenUrl = $GatewayListenUrl
        TimeZoneId      = $TimeZoneId
        AllowedOrigins  = $AllowedOrigins
        ServiceAccount  = $ServiceAccount
    }
    # 下列条件项只在调用者明确指定相应可选配置时加入部署参数表。
    if ($KnownProxies.Count -gt 0) {
        $deployArgs.KnownProxies = $KnownProxies
    }
    if ($RequireHttps) {
        $deployArgs.RequireHttps = $true
    }
    if ($AllowInsecureHttp) {
        $deployArgs.AllowInsecureHttp = $true
    }
    if ($AllowPrivilegedServiceAccount) {
        $deployArgs.AllowPrivilegedServiceAccount = $true
    }
    if ($null -ne $credential) {
        $deployArgs.Credential = $credential
    }
    & $deployScript @deployArgs
}
finally {
    # 部署完成后清理暂存目录；失败时同样清理，避免残留半成品发布文件。
    Remove-Item -LiteralPath $publishDirectory -Recurse -Force -ErrorAction SilentlyContinue
    $credential = $null
}
