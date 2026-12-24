param(
    # 待部署的发布文件目录；发布包内的安装脚本默认使用脚本所在目录。
    [string]$SourceDirectory = $PSScriptRoot,
    [string]$InstallDir = "",
    [string]$DataDir = "",
    [string]$RecordingDir = "",
    [string]$ListenUrl = "http://0.0.0.0:5000",
    # 注册为 Windows 服务并随系统自动启动；托盘不再负责拉起 API。
    [switch]$InstallAsService,
    # 仅停止并删除已注册的 Windows 服务，不改动安装文件与数据。
    [switch]$RemoveService,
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

$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
# 稍后需要设置数据目录 ACL，因此要求管理员权限。
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "请以管理员身份运行 PowerShell，再执行此安装脚本。"
}

if ($RemoveService) {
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
$paths = Get-RoomControlInstallPaths -InstallDir $InstallDir -DataDir $DataDir -RecordingDir $RecordingDir
$InstallDir = $paths.InstallDir
$DataDir = $paths.DataDir
$RecordingDir = $paths.RecordingDir

if ($RequireHttps -and $AllowInsecureHttp) {
    throw "-RequireHttps 与 -AllowInsecureHttp 不能同时使用。"
}

$listenUrlMatch = [regex]::Match(
    $ListenUrl,
    '^(?<scheme>https?)://(?<host>\[[^\]]+\]|[^/:]+)(?::(?<port>\d+))?$',
    [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
if (-not $listenUrlMatch.Success) {
    throw "无法解析监听地址：$ListenUrl"
}
$listenScheme = $listenUrlMatch.Groups['scheme'].Value.ToLowerInvariant()
$listenHost = $listenUrlMatch.Groups['host'].Value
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

$hostAddress = $listenHost.TrimStart('[').TrimEnd(']')
$listenIsLoopback = $listenHost -ieq "localhost"
$listenAddress = $null
if ([System.Net.IPAddress]::TryParse($hostAddress, [ref]$listenAddress) -and
    [System.Net.IPAddress]::IsLoopback($listenAddress)) {
    $listenIsLoopback = $true
}
$isHttpListener = $listenScheme -eq "http"
if ($isHttpListener -and -not $listenIsLoopback -and -not $AllowInsecureHttp) {
    throw "非回环 HTTP 监听会明文传输密码和会话 Cookie。请配置 HTTPS，或显式传入 -AllowInsecureHttp 接受此风险。"
}
if ($AllowInsecureHttp -and -not $isHttpListener) {
    throw "-AllowInsecureHttp 仅适用于 HTTP 监听地址。"
}

$knownProxyValues = @(
    $KnownProxies |
        ForEach-Object { $_ -split ',' } |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_.Length -gt 0 })
foreach ($knownProxy in $knownProxyValues) {
    $knownProxyAddress = $null
    if (-not [System.Net.IPAddress]::TryParse($knownProxy, [ref]$knownProxyAddress)) {
        throw "转发代理地址「$knownProxy」无效；-KnownProxies 只接受 IP 地址。"
    }
}

if ([string]::IsNullOrWhiteSpace($SourceDirectory) -or -not (Test-Path -LiteralPath $SourceDirectory)) {
    throw "找不到发布文件目录：$SourceDirectory"
}
$sourcePath = (Resolve-Path -LiteralPath $SourceDirectory).Path
if (-not (Test-Path -LiteralPath (Join-Path $sourcePath "RoomControl.Api.dll"))) {
    throw "发布文件目录缺少 RoomControl.Api.dll：$sourcePath"
}
$mediaMtxDirectory = Join-Path $sourcePath "mediamtx"
foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
    if (-not (Test-Path -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile))) {
        throw "发布文件目录缺少 MediaMTX 文件 $mediaMtxFile：$mediaMtxDirectory"
    }
}

# 框架依赖发布要求目标机已安装运行时；缺失时直接提示，而不是等到启动阶段才失败。
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "未找到 dotnet 命令。请安装 .NET 10 ASP.NET Core 运行时后重试。"
}
$runtimeList = & dotnet --list-runtimes
if ($LASTEXITCODE -ne 0 -or -not ($runtimeList -match 'Microsoft\.AspNetCore\.App 10\.')) {
    throw "需要 .NET 10 ASP.NET Core 运行时。请安装后重新运行此安装脚本。"
}

# 部署一旦停止或新建了服务，后续任一步骤失败都要把服务重新拉起来，避免中断后平台一直停着。
$restoreServiceOnFailure = $false
trap {
    $deploymentError = $_
    if ($restoreServiceOnFailure) {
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

function Read-AdminCredential {
    # 空用户名使用默认值；去除首尾空格以避免创建后难以登录的账号。
    $adminUsername = Read-Host "管理员用户名 [admin]"
    if ([string]::IsNullOrWhiteSpace($adminUsername)) {
        $adminUsername = "admin"
    }
    $adminUsername = $adminUsername.Trim()

    # 密码不回显；仅在数据库首次创建管理员时使用，不写入启动脚本。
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
    return [System.Management.Automation.PSCredential]::new($adminUsername, $password)
}

function Get-ExistingAdminUsername {
    param([string]$InstallDir)

    $startScript = Join-Path $InstallDir "Start-RoomControl.ps1"
    if (-not (Test-Path -LiteralPath $startScript)) {
        return "admin"
    }
    # 旧启动脚本里的用户名用于升级后继续生成脚本；单引号会转义为两个单引号。
    try {
        $content = Get-Content -LiteralPath $startScript -Raw -Encoding UTF8
    }
    catch {
        return "admin"
    }
    $match = [regex]::Match(
        $content,
        "Authentication__AdminUser\s*=\s*'((?:[^']|'')*)'")
    if (-not $match.Success) {
        return "admin"
    }
    return $match.Groups[1].Value.Replace("''", "'")
}

# 数据库已存在视为升级安装：沿用现有管理员，不再交互输入凭据。
$databasePath = Join-Path $DataDir "roomcontrol.db"
$hasExistingDatabase = Test-Path -LiteralPath $databasePath
if ($hasExistingDatabase) {
    $adminUsername = Get-ExistingAdminUsername -InstallDir $InstallDir
    $plainPassword = $null
    Write-Host "检测到已有数据库，本次为升级安装，将沿用现有管理员账号与密码。"
}
else {
    if ($null -eq $Credential) {
        $Credential = Read-AdminCredential
    }
    $adminUsername = $Credential.UserName
    $plainPassword = $Credential.GetNetworkCredential().Password
    if ($plainPassword.Length -lt 12) {
        throw "管理员密码至少需要 12 个字符。"
    }
}

$logDirectory = Join-Path $DataDir "logs"
# 先创建目标目录，确保后续复制与日志重定向有可写位置。
New-Item -ItemType Directory -Force -Path $InstallDir, $DataDir, $logDirectory | Out-Null
$dataPath = [System.IO.Path]::GetFullPath($DataDir).TrimEnd('\')
# 拒绝磁盘根目录，避免 ACL 命令意外作用于整块磁盘。
if ($dataPath -eq [System.IO.Path]::GetPathRoot($dataPath).TrimEnd('\')) {
    throw "数据目录不能设置为磁盘根目录。"
}
# SQLite 文件包含账号哈希和站点数据，仅允许当前用户、SYSTEM 与本机管理员访问。
# 只对目录设置可继承规则：对文件同样附带 (OI)(CI) 会使其丢失权限，升级后数据库无法读取。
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

$installPath = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$mediaMtxConfigPath = Join-Path $dataPath "mediamtx.yml"
if (-not (Test-Path -LiteralPath $mediaMtxConfigPath)) {
    $previousMediaMtxConfig = Join-Path $installPath "mediamtx\mediamtx.yml"
    $sourceMediaMtxConfig = Join-Path $sourcePath "mediamtx\mediamtx.yml"
    $configToPreserve = if (Test-Path -LiteralPath $previousMediaMtxConfig) {
        $previousMediaMtxConfig
    }
    else {
        $sourceMediaMtxConfig
    }
    Copy-Item -LiteralPath $configToPreserve -Destination $mediaMtxConfigPath -Force
}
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
$apiDllPath = Join-Path $installPath "RoomControl.Api.dll"
Get-CimInstance Win32_Process | Where-Object {
    $_.Name -in @("dotnet.exe", "RoomControl.Api.exe", "RoomControl.Tray.exe") -and
    $_.ProcessId -ne $PID -and
    $_.CommandLine -like "*$installPath*"
} | ForEach-Object {
    if (Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue) {
        & (Join-Path $env:SystemRoot "System32\taskkill.exe") /PID $_.ProcessId /T /F | Out-Null
        if ($LASTEXITCODE -ne 0 -and (Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue)) {
            throw "无法停止旧进程（PID $($_.ProcessId)）及其子进程。"
        }
    }
}

# 保存升级前的完整安装目录，供 Rollback-RoomControl.ps1 回滚。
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
$trayPath = Join-Path $InstallDir "RoomControl.Tray.exe"
$launcherConfigPath = Join-Path $installPath "RoomControl.Tray.json"
$existingLauncher = $null
if ($hasExistingDatabase -and (Test-Path -LiteralPath $launcherConfigPath)) {
    try {
        $candidateLauncher = Get-Content -LiteralPath $launcherConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($candidateLauncher.installDir -eq $installPath -and $candidateLauncher.dataDir -eq $dataPath) {
            $existingLauncher = $candidateLauncher
        }
    }
    catch {
        Write-Warning "现有托盘配置无法解析：$launcherConfigPath"
    }
}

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

$launcherConfig = [ordered]@{
    installDir                = $installPath
    dataDir                   = $dataPath
    port                      = $listenPort
    listenHost                = $listenHost
    autoStartWithWindows      = $autoStartWithWindows
    startPlatformOnTrayLaunch = $startPlatformOnTrayLaunch
}
if ($null -ne $existingLauncher -and $null -ne $existingLauncher.PSObject.Properties['recordingRoot']) {
    $launcherConfig.recordingRoot = $existingLauncher.recordingRoot
}

# 创建所有用户可见的开始菜单快捷方式；安装进程是提权的，不能直接启动托盘程序。
$startMenuPath = $null
if (Test-Path -LiteralPath $trayPath) {
    $startMenuDirectory = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\RoomControl"
    New-Item -ItemType Directory -Force -Path $startMenuDirectory | Out-Null
    $startMenuPath = Join-Path $startMenuDirectory "RoomControl 管理器.lnk"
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
$productionSettingsPath = Join-Path $InstallDir "appsettings.Production.json"
$siteTimeZone = $TimeZoneId
$requireHttpsValue = [bool]$RequireHttps
$allowInsecureHttpValue = [bool]$AllowInsecureHttp
$currentSettings = $null
# 允许逗号分隔或多值数组两种写法，避免把 "https://a,https://b" 当成一个来源。
$allowedOriginValues = @(
    $AllowedOrigins |
        ForEach-Object { $_ -split ',' } |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_.Length -gt 0 })
# 升级且未显式传参时保留原有安全设置，避免覆盖站点管理员在配置文件里的调整。
if (Test-Path -LiteralPath $productionSettingsPath) {
    try {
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
$cameraSettings = [ordered]@{
    MediaMtxApiUrl = "http://127.0.0.1:9997"
    MediaMtxWebRtcUrl = ""
}
if ($null -ne $currentSettings -and
    $null -ne $currentSettings.PSObject.Properties['Camera'] -and
    $null -ne $currentSettings.Camera) {
    foreach ($property in $currentSettings.Camera.PSObject.Properties) {
        $cameraSettings[$property.Name] = $property.Value
    }
}
$usingDefaultRecordingDir = $false
if (-not $hasExistingDatabase -and [string]::IsNullOrWhiteSpace([string]$cameraSettings.RecordingRoot) -and
    ($null -eq $currentSettings -or $null -eq $currentSettings.PSObject.Properties['RecordingStorage'] -or
        [string]::IsNullOrWhiteSpace([string]$currentSettings.RecordingStorage.Root))) {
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
    $usesDefaultRecordingDir = $usingDefaultRecordingDir -or
        ($hasExistingDatabase -and $cameraSettings.RecordingRoot -eq $RecordingDir -and
            ($null -eq $currentSettings -or $null -eq $currentSettings.PSObject.Properties['RecordingStorage'] -or
                [string]::IsNullOrWhiteSpace([string]$currentSettings.RecordingStorage.Root)))
    $baseRecordingRoot = ""
    $baseSettingsPath = Join-Path $installPath "appsettings.json"
    if ($usesDefaultRecordingDir -and (Test-Path -LiteralPath $baseSettingsPath)) {
        try {
            $baseSettings = Get-Content -LiteralPath $baseSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $baseSettings.RecordingStorage) {
                $baseRecordingRoot = [string]$baseSettings.RecordingStorage.Root
            }
        }
        catch {
            Write-Warning "无法读取应用默认录像配置，托盘将沿用部署配置：$baseSettingsPath"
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
$launcherJson = $launcherConfig | ConvertTo-Json
[System.IO.File]::WriteAllText(
    $launcherConfigPath,
    $launcherJson,
    (New-Object System.Text.UTF8Encoding($false)))
& icacls.exe $launcherConfigPath /grant "$($currentUser):(W)" /C | Out-Null
if ($LASTEXITCODE -ne 0) { throw "无法授予当前用户托盘配置文件写入权限：$launcherConfigPath" }

$mediaMtxSettings = [ordered]@{
    Enabled = $true
    ConfigPath = $mediaMtxConfigPath
}
if ($null -ne $currentSettings -and
    $null -ne $currentSettings.PSObject.Properties['Camera'] -and
    $null -ne $currentSettings.Camera -and
    $null -ne $currentSettings.Camera.PSObject.Properties['MediaMtx'] -and
    $null -ne $currentSettings.Camera.MediaMtx) {
    foreach ($property in $currentSettings.Camera.MediaMtx.PSObject.Properties) {
        $mediaMtxSettings[$property.Name] = $property.Value
    }
}
if ([string]::IsNullOrWhiteSpace([string]$mediaMtxSettings.ConfigPath)) {
    $mediaMtxSettings.ConfigPath = $mediaMtxConfigPath
}
$cameraSettings.MediaMtx = $mediaMtxSettings
if ($InstallAsService) {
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
        $productionSettings.RecordingStorage = $currentSettings.RecordingStorage
    }
}
else {
    $productionSettings = [ordered]@{}
    if ($null -ne $currentSettings) {
        foreach ($property in $currentSettings.PSObject.Properties) {
            $productionSettings[$property.Name] = $property.Value
        }
    }

    $authenticationSettings = [ordered]@{}
    if ($null -ne $currentSettings -and
        $null -ne $currentSettings.PSObject.Properties['Authentication'] -and
        $null -ne $currentSettings.Authentication) {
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
        foreach ($property in $currentSettings.ForwardedHeaders.PSObject.Properties) {
            $forwardedHeadersSettings[$property.Name] = $property.Value
        }
    }
    $forwardedHeadersSettings.KnownProxies = $knownProxyValues
    $productionSettings.ForwardedHeaders = $forwardedHeadersSettings
    $productionSettings.Camera = $cameraSettings
}
[System.IO.File]::WriteAllText(
    $productionSettingsPath,
    ($productionSettings | ConvertTo-Json -Depth 5),
    (New-Object System.Text.UTF8Encoding($false)))

# 生成回滚脚本：恢复上一次安装文件并重启服务；数据库结构不随文件回滚。
$rollbackScript = Join-Path $InstallDir "Rollback-RoomControl.ps1"
$quotedServiceName = $ServiceName.Replace("'", "''")
$rollbackContent = @"
`$ErrorActionPreference = "Stop"
`$installDir = `$PSScriptRoot
`$previous = Join-Path `$installDir "previous"
`$marker = Join-Path `$previous "backup-complete.txt"
if (-not (Test-Path -LiteralPath `$marker)) { throw "没有完整的升级备份，无法自动回滚：`$previous" }
`$service = Get-Service -Name '$quotedServiceName' -ErrorAction SilentlyContinue
if (`$null -ne `$service -and `$service.Status -ne "Stopped") {
    Stop-Service -Name '$quotedServiceName' -Force
    `$service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
}
Get-CimInstance Win32_Process | Where-Object {
    `$_.Name -in @("dotnet.exe", "RoomControl.Api.exe", "RoomControl.Tray.exe") -and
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
`$backedUp = @{}
Get-ChildItem -LiteralPath `$previous -Recurse -File -Force | ForEach-Object {
    `$backedUp[`$_.FullName.Substring(`$previous.Length + 1)] = `$true
}
`$previousPrefix = `$previous.TrimEnd('\') + '\'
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
    $serviceExe = Join-Path $InstallDir "RoomControl.Api.exe"
    if (-not (Test-Path -LiteralPath $serviceExe)) {
        throw "服务模式需要 RoomControl.Api.exe，但安装目录中不存在：$serviceExe"
    }
    # 同名服务存在时先删除再重建，确保 binPath 与启动参数跟随本次部署。
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -ne $existing) {
        if ($existing.Status -ne "Stopped") {
            Stop-Service -Name $ServiceName -Force
            $existing.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
        }
        & sc.exe delete $ServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "无法删除旧的 Windows 服务 $ServiceName。" }
        # SCM 删除是异步的，等待名称真正释放后再创建。
        for ($attempt = 0; $attempt -lt 20; $attempt++) {
            if ($null -eq (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 500
        }
    }
    $serviceBinPath = '"' + $serviceExe + '" --urls "' + $ListenUrl + '"'
    $serviceAccountName = $ServiceAccount.Trim()
    if ([string]::IsNullOrWhiteSpace($serviceAccountName)) {
        throw "服务运行账户不能为空。"
    }
    $serviceAccountSid = switch ($serviceAccountName.ToLowerInvariant()) {
        'localsystem' { 'S-1-5-18' }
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
        $grantTarget = if ($null -ne $serviceAccountSid) { "*$serviceAccountSid" } else { $serviceAccountName }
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

$startScript = Join-Path $InstallDir "Start-RoomControl.ps1"
$quotedDataDir = $DataDir.Replace("'", "''")
$quotedListenUrl = $ListenUrl.Replace("'", "''")
$quotedAdminUsername = $adminUsername.Replace("'", "''")
# 生成不含明文密码的重启脚本；数据库已有管理员时，空密码不会重置该账号。
$startScriptContent = @"
`$ErrorActionPreference = "Stop"
`$service = Get-Service -Name '$quotedServiceName' -ErrorAction SilentlyContinue
if (`$null -ne `$service) {
    Start-Service -Name '$quotedServiceName'
    Write-Host "RoomControl Windows 服务已启动。"
    exit 0
}
`$env:ASPNETCORE_ENVIRONMENT = "Production"
`$env:ConnectionStrings__RoomControl = 'Data Source=$quotedDataDir\roomcontrol.db'
# Cookie 与摄像头密码共用 Data Protection 密钥环；放在数据目录内随备份一起保留。
`$env:DataProtection__KeysPath = '$quotedDataDir\keys'
`$env:Diagnostics__LogDirectory = '$quotedDataDir\logs'
`$env:Authentication__AdminUser = '$quotedAdminUsername'
# 数据库首次启动时已创建管理员；重启时留空密码，避免把密码保存到磁盘。
`$env:Authentication__AdminPassword = ""
`$env:ASPNETCORE_URLS = '$quotedListenUrl'
`$env:Camera__MediaMtx__ConfigPath = '$quotedDataDir\mediamtx.yml'
Set-Location -LiteralPath "`$PSScriptRoot"
& dotnet "`$PSScriptRoot\RoomControl.Api.dll"
"@
Set-Content -Path $startScript -Value $startScriptContent -Encoding UTF8

# 生成停止脚本，终止命令行指向本次安装路径的 dotnet 进程及其子进程。
$stopScript = Join-Path $InstallDir "Stop-RoomControl.ps1"
$stopScriptContent = @"
`$ErrorActionPreference = "Stop"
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
`$installPath = (Resolve-Path -LiteralPath "`$PSScriptRoot\RoomControl.Api.dll").Path
# 按应用 DLL 路径匹配，避免误停机器上的其他 dotnet 进程。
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
