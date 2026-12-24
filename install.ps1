param(
    # 应用文件、持久数据和监听地址可按部署环境覆盖。
    [string]$InstallDir = "",
    [string]$DataDir = "",
    [string]$RecordingDir = "",
    [string]$ListenUrl = "http://0.0.0.0:5000",
    # 注册为 Windows 服务；删除服务时可只运行 -RemoveService。
    [switch]$InstallAsService,
    [switch]$RemoveService,
    [string]$ServiceName = "RoomControl",
    [string]$TimeZoneId = "",
    # 反向代理终止 TLS 时强制会话 Cookie 带 Secure，并补充浏览器实际访问的来源。
    [switch]$RequireHttps,
    # 明确接受非回环 HTTP 明文传输凭据的风险。
    [switch]$AllowInsecureHttp,
    [string[]]$AllowedOrigins = @(),
    [string[]]$KnownProxies = @(),
    # 服务运行账户；默认 NT AUTHORITY\LocalService，避免应用进程继承 SYSTEM 权限。
    [string]$ServiceAccount = "NT AUTHORITY\LocalService",
    # 明确接受 LocalSystem 高权限模式；除非显式指定，否则拒绝。
    [switch]$AllowPrivilegedServiceAccount,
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
$repositoryRoot = $PSScriptRoot
$apiProject = Join-Path $repositoryRoot "backend\RoomControl.Api\RoomControl.Api.csproj"
$trayProject = Join-Path $repositoryRoot "backend\RoomControl.Tray\RoomControl.Tray.csproj"
$webDirectory = Join-Path $repositoryRoot "web"
$deployScript = Join-Path $repositoryRoot "scripts\Deploy-RoomControl.ps1"
$mediaMtxDirectory = Join-Path $repositoryRoot "backend\RoomControl.Api\mediamtx"
$buildRequirements = Join-Path $repositoryRoot "scripts\BuildRequirements.ps1"
$installPathsScript = Join-Path $repositoryRoot "scripts\InstallPaths.ps1"
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
# 部署时需要设置数据目录 ACL，因此在构建前先检查权限。
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "请以管理员身份运行 PowerShell，再执行此安装脚本。"
}

# 缺少任一项目文件通常表示脚本不是从仓库根目录执行。
if (-not (Test-Path $apiProject) -or -not (Test-Path $trayProject) -or -not (Test-Path $webDirectory) -or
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
$InstallDir = $paths.InstallDir
$DataDir = $paths.DataDir
$RecordingDir = $paths.RecordingDir

. $buildRequirements
foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
    if (-not (Test-Path -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile))) {
        throw "本地缺少 MediaMTX 文件：$(Join-Path $mediaMtxDirectory $mediaMtxFile)。请先将 MediaMTX 文件放入该目录后重试；安装过程不会联网下载。"
    }
}
Assert-MediaMtxAuthConfiguration -ConfigPath (Join-Path $mediaMtxDirectory "mediamtx.yml")
$mediaMtxVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo(
    (Join-Path $mediaMtxDirectory "mediamtx.exe")).ProductVersion
if ($mediaMtxVersion -notmatch "(?<!\d)v?1\.22\.1(?!\d)") {
    throw "本地 MediaMTX 版本不正确，要求 1.22.1，实际版本：$mediaMtxVersion。"
}

Assert-BuildRequirements

# 数据库已存在视为升级安装：沿用现有账号与密码，不再提示凭据。
$databasePath = Join-Path $DataDir "roomcontrol.db"
$isUpgrade = Test-Path -LiteralPath $databasePath
$credential = $null
if ($isUpgrade) {
    Write-Host "检测到已有数据库，本次为升级安装，将沿用现有管理员账号与密码。"
}
else {
    # 空用户名使用默认值；去除首尾空格以避免创建后难以登录的账号。
    $adminUsername = Read-Host "管理员用户名 [admin]"
    if ([string]::IsNullOrWhiteSpace($adminUsername)) {
        $adminUsername = "admin"
    }
    $adminUsername = $adminUsername.Trim()

    # 密码不回显；构建前完成校验，避免长时间构建后才发现输入无效。
    $password = Read-Host "设置管理员密码（至少 12 个字符）" -AsSecureString
    $passwordAgain = Read-Host "再次输入管理员密码" -AsSecureString
    $plainPassword = (New-Object System.Net.NetworkCredential("", $password)).Password
    $plainPasswordAgain = (New-Object System.Net.NetworkCredential("", $passwordAgain)).Password
    if ($plainPassword.Length -lt 12) {
        throw "管理员密码至少需要 12 个字符。"
    }
    if (-not [string]::Equals($plainPassword, $plainPasswordAgain, [StringComparison]::Ordinal)) {
        throw "两次输入的管理员密码不一致。"
    }
    # 凭据以 PSCredential 传给部署脚本，明文密码只在安装进程中短暂存在。
    $credential = [System.Management.Automation.PSCredential]::new($adminUsername, $password)
    $plainPassword = $null
    $plainPasswordAgain = $null
}

# 发布暂存目录按当前进程 PID 命名，避免与并发安装冲突。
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

    # 托盘程序与 API 部署在同一目录，供开始菜单快捷方式和托盘发现平台进程使用。
    Write-Host "正在发布托盘管理器..."
    & dotnet publish $trayProject -c Release -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw "托盘管理器发布失败。" }

    Write-Host "正在复制本地 MediaMTX 文件..."
    $mediaMtxPublishDirectory = Join-Path $publishDirectory "mediamtx"
    New-Item -ItemType Directory -Force -Path $mediaMtxPublishDirectory | Out-Null
    foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
        Copy-Item -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile) `
            -Destination $mediaMtxPublishDirectory -Force
    }

    # 将前端静态文件放入 API 的 wwwroot，由同一进程提供网页、API 和 SignalR。
    $webRoot = Join-Path $publishDirectory "wwwroot"
    New-Item -ItemType Directory -Force -Path $webRoot | Out-Null
    Copy-Item -Path (Join-Path $webDirectory "dist\*") -Destination $webRoot -Recurse -Force

    $deployArgs = @{
        SourceDirectory = $publishDirectory
        InstallDir      = $InstallDir
        DataDir         = $DataDir
        RecordingDir    = $RecordingDir
        ListenUrl       = $ListenUrl
        InstallAsService = $InstallAsService
        ServiceName     = $ServiceName
        TimeZoneId      = $TimeZoneId
        AllowedOrigins  = $AllowedOrigins
        ServiceAccount  = $ServiceAccount
    }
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
