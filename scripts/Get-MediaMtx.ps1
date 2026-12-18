param(
    [Parameter(Mandatory = $true)]
    [string]$DestinationDirectory,
    [string]$ArchivePath = "",
    [string]$ExistingMediaMtxDirectory = ""
)

$ErrorActionPreference = "Stop"
$version = "1.22.1"
$assetName = "mediamtx_v${version}_windows_amd64.zip"
$expectedSha256 = "6e089bab90e6bc95ac1493665935c27c6f0c317df085785f14ed704c366b80a2"
$downloadUrl = "https://github.com/bluenviron/mediamtx/releases/download/v${version}/${assetName}"
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$configTemplate = Join-Path $repositoryRoot "scripts\mediamtx.yml"
$temporaryDirectory = Join-Path $env:TEMP "RoomControl-MediaMTX-$PID"
$downloadedArchive = [string]::IsNullOrWhiteSpace($ArchivePath)
$destination = Join-Path $DestinationDirectory "mediamtx"

if (-not (Test-Path -LiteralPath $configTemplate)) {
    throw "MediaMTX default configuration template was not found: $configTemplate"
}

if ($downloadedArchive) {
    $existingDirectories = @($destination)
    if (-not [string]::IsNullOrWhiteSpace($ExistingMediaMtxDirectory)) {
        $existingDirectories += $ExistingMediaMtxDirectory
    }

    foreach ($existingDirectory in ($existingDirectories | Select-Object -Unique)) {
        $existingExecutable = Join-Path $existingDirectory "mediamtx.exe"
        $existingLicense = Join-Path $existingDirectory "LICENSE"
        if (-not (Test-Path -LiteralPath $existingExecutable) -or
            -not (Test-Path -LiteralPath $existingLicense)) {
            continue
        }

        $existingVersion = ""
        $versionFile = Join-Path $existingDirectory "version.txt"
        if (Test-Path -LiteralPath $versionFile) {
            $existingVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
        }
        if ($existingVersion -ne $version) {
            $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($existingExecutable)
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
        $ArchivePath = Join-Path $temporaryDirectory $assetName
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $downloadUrl -OutFile $ArchivePath
    }

    if (-not (Test-Path -LiteralPath $ArchivePath)) {
        throw "MediaMTX release archive was not found: $ArchivePath"
    }

    $actualSha256 = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha256 -ne $expectedSha256) {
        throw "MediaMTX $version archive SHA256 verification failed."
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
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
