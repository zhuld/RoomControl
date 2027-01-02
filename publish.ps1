param(
    # 版本号用于发布目录与压缩包命名；缺省取 git describe 结果。
    # -Version 指定输出包版本标签；留空时从 Git 标签推导，无法获取时回退到当天日期。
    [string]$Version = "",
    # -OutputDir 指定版本目录和 ZIP 包的输出位置。
    [string]$OutputDir = (Join-Path $PSScriptRoot "artifacts"),
    # 目标运行时决定压缩包里是否带平台可执行文件；发布包按框架依赖方式生成。
    # -Runtime 指定后端发布运行时标识；当前 MediaMTX 随包资产只支持 win-x64。
    [string]$Runtime = "win-x64",
    # 本机已安装前端依赖且无需重新还原时（例如正在运行 Vite 开发服务器）跳过 npm ci。
    # -SkipNpmInstall 跳过 npm ci，但仍会执行前端构建。
    [switch]$SkipNpmInstall
)

# 任何非零错误都终止打包，避免生成缺少前端或后端的半成品压缩包。
$ErrorActionPreference = "Stop"
# $repositoryRoot 是本脚本所在的仓库根目录。
$repositoryRoot = $PSScriptRoot
# $apiProject 与 $trayProject 分别标识需要发布的 API 和托盘 .NET 项目。
$apiProject = Join-Path $repositoryRoot "backend\RoomControl.Api\RoomControl.Api.csproj"
$gatewayProject = Join-Path $repositoryRoot "backend\RoomControl.Gateway.Host\RoomControl.Gateway.Host.csproj"
$mediaHostProject = Join-Path $repositoryRoot "backend\RoomControl.Media.Host\RoomControl.Media.Host.csproj"
$realtimeHostProject = Join-Path $repositoryRoot "backend\RoomControl.Realtime.Host\RoomControl.Realtime.Host.csproj"
$schedulerHostProject = Join-Path $repositoryRoot "backend\RoomControl.Scheduler.Host\RoomControl.Scheduler.Host.csproj"
$trayProject = Join-Path $repositoryRoot "backend\RoomControl.Tray\RoomControl.Tray.csproj"
# $webDirectory、$deployScript 与 $installPathsScript 分别定位前端、部署逻辑及路径解析脚本。
$webDirectory = Join-Path $repositoryRoot "web"
$deployScript = Join-Path $repositoryRoot "scripts\Deploy-RoomControl.ps1"
$installPathsScript = Join-Path $repositoryRoot "scripts\InstallPaths.ps1"
# $mediaMtxDirectory 保存发布所需的本地 MediaMTX 资产。
$mediaMtxDirectory = Join-Path $repositoryRoot "backend\RoomControl.Api\mediamtx"
# $buildRequirements 指向构建工具和最低版本检查脚本。
$buildRequirements = Join-Path $repositoryRoot "scripts\BuildRequirements.ps1"

# 缺少任一项目文件通常表示脚本不是从仓库根目录执行。
if (-not (Test-Path $apiProject) -or -not (Test-Path $gatewayProject) -or
    -not (Test-Path $mediaHostProject) -or -not (Test-Path $realtimeHostProject) -or
    -not (Test-Path $schedulerHostProject) -or -not (Test-Path $trayProject) -or -not (Test-Path $webDirectory) -or
    -not (Test-Path $deployScript) -or -not (Test-Path $buildRequirements) -or -not (Test-Path $installPathsScript)) {
    throw "请从项目根目录运行 publish.ps1。"
}
if ($Runtime -ne "win-x64") {
    throw "随包 MediaMTX 当前仅提供 Windows x64；请使用 -Runtime win-x64。"
}

. $buildRequirements
# $mediaMtxFile 逐一表示随发布包分发且必须存在的 MediaMTX 文件。
foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
    if (-not (Test-Path -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile))) {
        throw "本地缺少 MediaMTX 文件：$(Join-Path $mediaMtxDirectory $mediaMtxFile)。请先将 MediaMTX 文件放入该目录后重试；发布过程不会联网下载 MediaMTX。"
    }
}
Assert-MediaMtxAuthConfiguration -ConfigPath (Join-Path $mediaMtxDirectory "mediamtx.yml")
# $mediaMtxVersion 读取自本地可执行文件的产品版本，用于确认资产版本固定且兼容。
$mediaMtxVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo(
    (Join-Path $mediaMtxDirectory "mediamtx.exe")).ProductVersion
if ($mediaMtxVersion -notmatch "(?<!\d)v?1\.23\.0(?!\d)") {
    throw "本地 MediaMTX 版本不正确，要求 1.23.0，实际版本：$mediaMtxVersion。"
}

Assert-BuildRequirements

# 若未提供显式版本，$Version 先尝试使用最近 Git 描述；取不到时改用 YYYYMMDD 日期。
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (& git -C $repositoryRoot describe --tags --always 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($Version)) {
        $Version = Get-Date -Format "yyyyMMdd"
    }
    $Version = $Version.Trim()
}

# $packageName 组合版本和运行时形成发布名；其余变量分别是目录、归档和临时构建目录。
$packageName = "RoomControl-$Version-$Runtime"
$packageDirectory = Join-Path $OutputDir $packageName
$zipPath = Join-Path $OutputDir "$packageName.zip"
$stagingDirectory = Join-Path $env:TEMP "RoomControl-package-$PID"

# 发布目录可能已存在，先清空避免旧文件混入发布包。
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
if (Test-Path -LiteralPath $packageDirectory) {
    Remove-Item -LiteralPath $packageDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

try {
    # npm 命令需要在 web 目录执行；内层 finally 保证失败时也恢复原工作目录。
    Push-Location $webDirectory
    try {
        # 用锁文件还原依赖，确保构建结果与仓库依赖版本一致。
        Write-Host "正在安装前端依赖并构建网页..."
        # $SkipNpmInstall 为真时复用本地已安装依赖，否则先按锁文件还原。
        if (-not $SkipNpmInstall) {
            & npm ci
            if ($LASTEXITCODE -ne 0) { throw "npm ci 执行失败。" }
        }
        & npm run build
        if ($LASTEXITCODE -ne 0) { throw "前端构建失败。" }
    }
    finally {
        Pop-Location
    }

    Write-Host "正在发布后端（框架依赖，$Runtime）..."
    & dotnet publish $apiProject -c Release -r $Runtime --self-contained false -o $stagingDirectory
    if ($LASTEXITCODE -ne 0) { throw "后端发布失败。" }

    # 独立 CIP 网关默认启用，负责持有中控设备连接，随发布包放在 gateway 子目录。
    Write-Host "正在发布独立 CIP 网关..."
    $gatewayPublishDirectory = Join-Path $stagingDirectory "gateway"
    New-Item -ItemType Directory -Force -Path $gatewayPublishDirectory | Out-Null
    & dotnet publish $gatewayProject -c Release -r $Runtime --self-contained false -o $gatewayPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立 CIP 网关发布失败。" }

    # 独立媒体服务默认启用，负责媒体数据库与录像读写，随发布包放在 mediahost 子目录。
    Write-Host "正在发布独立媒体服务..."
    $mediaHostPublishDirectory = Join-Path $stagingDirectory "mediahost"
    New-Item -ItemType Directory -Force -Path $mediaHostPublishDirectory | Out-Null
    & dotnet publish $mediaHostProject -c Release -r $Runtime --self-contained false -o $mediaHostPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立媒体服务发布失败。" }

    Write-Host "正在发布独立实时宿主..."
    $realtimeHostPublishDirectory = Join-Path $stagingDirectory "realtimehost"
    New-Item -ItemType Directory -Force -Path $realtimeHostPublishDirectory | Out-Null
    & dotnet publish $realtimeHostProject -c Release -r $Runtime --self-contained false -o $realtimeHostPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立实时宿主发布失败。" }

    Write-Host "正在发布独立调度宿主..."
    $schedulerHostPublishDirectory = Join-Path $stagingDirectory "schedulerhost"
    New-Item -ItemType Directory -Force -Path $schedulerHostPublishDirectory | Out-Null
    & dotnet publish $schedulerHostProject -c Release -r $Runtime --self-contained false -o $schedulerHostPublishDirectory
    if ($LASTEXITCODE -ne 0) { throw "独立调度宿主发布失败。" }

    # 托盘管理器面向 .NET 10-windows，随 Windows 桌面运行时部署。
    Write-Host "正在发布托盘管理器..."
    & dotnet publish $trayProject -c Release -o $stagingDirectory
    if ($LASTEXITCODE -ne 0) { throw "托盘管理器发布失败。" }

    Write-Host "正在复制本地 MediaMTX 文件..."
    # $mediaMtxPublishDirectory 是暂存目录中的媒体服务器资产目录。
    $mediaMtxPublishDirectory = Join-Path $stagingDirectory "mediamtx"
    New-Item -ItemType Directory -Force -Path $mediaMtxPublishDirectory | Out-Null
    # $mediaMtxFile 逐一表示要写入临时发布目录的 MediaMTX 资产。
    foreach ($mediaMtxFile in @("mediamtx.exe", "mediamtx.yml", "LICENSE")) {
        Copy-Item -LiteralPath (Join-Path $mediaMtxDirectory $mediaMtxFile) `
            -Destination $mediaMtxPublishDirectory -Force
    }

    # 发布包只应包含程序文件，避免把本机开发数据库带进发布包。
    Get-ChildItem -LiteralPath $stagingDirectory -Filter "roomcontrol.db*" -Force -ErrorAction SilentlyContinue |
        Remove-Item -Force

    # EF Core Design 的构建主机只在设计时生成迁移用，运行期不需要。
    # $designHost 依次表示仅供 EF Core 设计期使用且无需随包发布的宿主目录名。
    foreach ($designHost in @("BuildHost-net472", "BuildHost-netcore")) {
        # $designHostPath 是当前设计期宿主在暂存目录中的完整路径。
        $designHostPath = Join-Path $stagingDirectory $designHost
        if (Test-Path -LiteralPath $designHostPath) {
            Remove-Item -LiteralPath $designHostPath -Recurse -Force
        }
    }

    # 将前端静态文件放入 API 的 wwwroot，由同一进程提供网页、API 和实时通道。
    # $webRoot 是 API 用于提供静态网页的发布目录。
    $webRoot = Join-Path $stagingDirectory "wwwroot"
    New-Item -ItemType Directory -Force -Path $webRoot | Out-Null
    Copy-Item -Path (Join-Path $webDirectory "dist\*") -Destination $webRoot -Recurse -Force

    # 发布包自带部署脚本，目标机无需 .NET SDK 或 Node.js 即可安装。
    Copy-Item -LiteralPath $deployScript -Destination (Join-Path $stagingDirectory "Install-RoomControl.ps1") -Force
    Copy-Item -LiteralPath $installPathsScript -Destination $stagingDirectory -Force

    # 分发的软件需附带许可证文件。
    # $licensePath 指向仓库根目录的许可证文件；仅在该文件存在时复制。
    $licensePath = Join-Path $repositoryRoot "License"
    if (Test-Path -LiteralPath $licensePath) {
        Copy-Item -LiteralPath $licensePath -Destination $stagingDirectory -Force
    }

    New-Item -ItemType Directory -Force -Path $packageDirectory | Out-Null
    Copy-Item -Path (Join-Path $stagingDirectory "*") -Destination $packageDirectory -Recurse -Force
}
finally {
    # 无论成功与否都清理暂存目录，避免残留半成品文件。
    Remove-Item -LiteralPath $stagingDirectory -Recurse -Force -ErrorAction SilentlyContinue
}

Compress-Archive -Path (Join-Path $packageDirectory "*") -DestinationPath $zipPath -Force

# $hash 是最终 ZIP 包的 SHA-256 摘要，便于校验传输完整性。
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
Write-Host ""
Write-Host "发布目录：$packageDirectory"
Write-Host "压缩包：$zipPath"
Write-Host "SHA256：$hash"
Write-Host "目标机需预装 .NET 10 ASP.NET Core 运行时和 Windows Desktop 运行时 - https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0"
Write-Host "解压后以管理员身份运行 Install-RoomControl.ps1。"
