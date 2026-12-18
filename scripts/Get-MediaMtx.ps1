param(
    [Parameter(Mandatory = $true)]
    [string]$DestinationDirectory,
    [string]$ArchivePath = ""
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

if (-not (Test-Path -LiteralPath $configTemplate)) {
    throw "MediaMTX default configuration template was not found: $configTemplate"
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

    $destination = Join-Path $DestinationDirectory "mediamtx"
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Copy-Item -LiteralPath $executablePath -Destination $destination -Force
    Copy-Item -LiteralPath $licensePath -Destination $destination -Force
    Copy-Item -LiteralPath $configTemplate -Destination (Join-Path $destination "mediamtx.yml") -Force
    Write-Host "Verified and added MediaMTX $version."
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
