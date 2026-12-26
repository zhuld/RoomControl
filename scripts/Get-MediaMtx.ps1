param(
    # $DestinationDirectory 是输出根目录；脚本会在其中创建 mediamtx 子目录。
    [Parameter(Mandatory = $true)]
    [string]$DestinationDirectory,
    # $ArchivePath 可指定本地归档以离线安装；留空时才从固定的 GitHub 版本下载。
    [string]$ArchivePath = "",
    # $ExistingMediaMtxDirectory 是可选的旧资产目录；版本匹配时可复用其中的可执行文件和许可证。
    [string]$ExistingMediaMtxDirectory = ""
)

# 让任何失败立即中止下载、校验或复制流程。
$ErrorActionPreference = "Stop"
# $version 固定所用 MediaMTX 发布版本；$assetName 是该版本的 Windows x64 压缩包文件名。
$version = "1.22.1"
$assetName = "mediamtx_v${version}_windows_amd64.zip"
# $expectedSha256 固定该归档的预期摘要，防止安装未校验的上游文件。
$expectedSha256 = "6e089bab90e6bc95ac1493665935c27c6f0c317df085785f14ed704c366b80a2"
# $downloadUrl 是与固定版本、Windows x64 资产名对应的上游下载 URL。
$downloadUrl = "https://github.com/bluenviron/mediamtx/releases/download/v${version}/${assetName}"
# $repositoryRoot、$configTemplate 和 $temporaryDirectory 分别定位仓库、默认配置模板及本进程的临时工作区。
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$configTemplate = Join-Path $repositoryRoot "scripts\mediamtx.yml"
$temporaryDirectory = Join-Path $env:TEMP "RoomControl-MediaMTX-$PID"
# $downloadedArchive 标识本次是否需要下载归档；$destination 是最终的 MediaMTX 输出目录。
$downloadedArchive = [string]::IsNullOrWhiteSpace($ArchivePath)
$destination = Join-Path $DestinationDirectory "mediamtx"

if (-not (Test-Path -LiteralPath $configTemplate)) {
    throw "MediaMTX default configuration template was not found: $configTemplate"
}

if ($downloadedArchive) {
    # $existingDirectories 是检查可复用资产的候选目录，避免无必要的重复下载。
    $existingDirectories = @($destination)
    if (-not [string]::IsNullOrWhiteSpace($ExistingMediaMtxDirectory)) {
        $existingDirectories += $ExistingMediaMtxDirectory
    }

    foreach ($existingDirectory in ($existingDirectories | Select-Object -Unique)) {
        # $existingExecutable 与 $existingLicense 是候选目录中必须同时存在的两个可复用文件。
        $existingExecutable = Join-Path $existingDirectory "mediamtx.exe"
        $existingLicense = Join-Path $existingDirectory "LICENSE"
        if (-not (Test-Path -LiteralPath $existingExecutable) -or
            -not (Test-Path -LiteralPath $existingLicense)) {
            continue
        }

        # $existingVersion 优先取版本标记文件；必要时再由二进制文件版本信息识别。
        $existingVersion = ""
        # $versionFile 是可选的版本标记文件；存在时优先读取其中记录的版本。
        $versionFile = Join-Path $existingDirectory "version.txt"
        if (Test-Path -LiteralPath $versionFile) {
            $existingVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
        }
        if ($existingVersion -ne $version) {
            # $versionInfo 提供可执行文件的产品和文件版本，供没有标记文件时校验。
            $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($existingExecutable)
            # $versionText 依次检查产品版本和文件版本字符串是否包含要求的版本号。
            foreach ($versionText in @($versionInfo.ProductVersion, $versionInfo.FileVersion)) {
                if ($versionText -match "(?<!\d)v?$([regex]::Escape($version))(?!\d)") {
                    $existingVersion = $version
                    break
                }
            }
        }
        if ($existingVersion -ne $version) {
            continue
        }

        New-Item -ItemType Directory -Force -Path $destination | Out-Null
        Copy-Item -LiteralPath $existingExecutable -Destination (Join-Path $destination "mediamtx.exe") -Force
        Copy-Item -LiteralPath $existingLicense -Destination (Join-Path $destination "LICENSE") -Force
        Copy-Item -LiteralPath $configTemplate -Destination (Join-Path $destination "mediamtx.yml") -Force
        [IO.File]::WriteAllText((Join-Path $destination "version.txt"), "$version`n", [Text.Encoding]::ASCII)
        Write-Host "Reusing existing MediaMTX $version; download skipped."
        return
    }
}

New-Item -ItemType Directory -Force -Path $temporaryDirectory | Out-Null
try {
    if ($downloadedArchive) {
        # 下载模式将归档写入临时工作区，并显式使用 TLS 1.2 连接上游。
        $ArchivePath = Join-Path $temporaryDirectory $assetName
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $downloadUrl -OutFile $ArchivePath
    }

    if (-not (Test-Path -LiteralPath $ArchivePath)) {
        throw "MediaMTX release archive was not found: $ArchivePath"
    }

    # $actualSha256 是实际归档的 SHA-256 小写摘要，用于与固定摘要逐字比较。
    $actualSha256 = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha256 -ne $expectedSha256) {
        throw "MediaMTX $version archive SHA256 verification failed."
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # $extractDirectory 是临时解压目录；$executablePath 与 $licensePath 指向归档中必需的资产。
    $extractDirectory = Join-Path $temporaryDirectory "extract"
    [System.IO.Compression.ZipFile]::ExtractToDirectory($ArchivePath, $extractDirectory)
    $executablePath = Join-Path $extractDirectory "mediamtx.exe"
    $licensePath = Join-Path $extractDirectory "LICENSE"
    if (-not (Test-Path -LiteralPath $executablePath) -or -not (Test-Path -LiteralPath $licensePath)) {
        throw "MediaMTX release archive is missing mediamtx.exe or LICENSE."
    }

    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Copy-Item -LiteralPath $executablePath -Destination $destination -Force
    Copy-Item -LiteralPath $licensePath -Destination $destination -Force
    Copy-Item -LiteralPath $configTemplate -Destination (Join-Path $destination "mediamtx.yml") -Force
    [IO.File]::WriteAllText((Join-Path $destination "version.txt"), "$version`n", [Text.Encoding]::ASCII)
    Write-Host "Verified and added MediaMTX $version."
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
