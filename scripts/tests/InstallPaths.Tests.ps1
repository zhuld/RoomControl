$ErrorActionPreference = "Stop"
. (Join-Path (Split-Path -Parent $PSScriptRoot) "InstallPaths.ps1")

function Assert-Equal($actual, $expected) {
    if ($actual -ne $expected) { throw "Expected '$expected', got '$actual'." }
}

$drive = [System.IO.Path]::GetPathRoot($env:TEMP)
$otherDrive = "R:\"
if (Get-PSDrive -Name R -ErrorAction SilentlyContinue) { throw "Test drive R: is already in use." }
New-PSDrive -Name R -PSProvider FileSystem -Root $env:TEMP | Out-Null
$script:inputs = @()
$script:readCount = 0
function Get-RoomControlAvailableDrives { @($drive, $otherDrive) }
function Read-Host($prompt) {
    $value = $script:inputs[$script:readCount]
    $script:readCount++
    return $value
}

$script:inputs = @("invalid", "0", "2")
$paths = Get-RoomControlInstallPaths
Assert-Equal $script:readCount 3
$root = Join-Path $otherDrive "RoomControl"
Assert-Equal $paths.InstallDir (Join-Path $root "Program")
Assert-Equal $paths.DataDir (Join-Path $root "Data")
Assert-Equal $paths.RecordingDir (Join-Path $root "Recordings")

$customInstall = Join-Path $drive "CustomProgram"
$customData = Join-Path $drive "CustomData"
$customRecording = Join-Path $drive "CustomRecordings"
$root = Join-Path $drive "RoomControl"
$script:readCount = 0
$paths = Get-RoomControlInstallPaths -InstallDir $customInstall -DataDir $customData
Assert-Equal $script:readCount 0
Assert-Equal $paths.InstallDir $customInstall
Assert-Equal $paths.DataDir $customData
Assert-Equal $paths.RecordingDir (Join-Path $root "Recordings")

$script:inputs = @("1")
$paths = Get-RoomControlInstallPaths -InstallDir $customInstall -RecordingDir $customRecording
Assert-Equal $paths.InstallDir $customInstall
Assert-Equal $paths.DataDir (Join-Path $root "Data")
Assert-Equal $paths.RecordingDir $customRecording

$failed = $false
try {
    Get-RoomControlInstallPaths -InstallDir $customInstall -DataDir $customData -RecordingDir (Join-Path $drive "bad%path") | Out-Null
}
catch { $failed = $true }
if (-not $failed) { throw "Expected an error for a recording directory containing percent." }

function Get-RoomControlAvailableDrives { @() }
$failed = $false
try { Get-RoomControlInstallPaths | Out-Null } catch { $failed = $true }
if (-not $failed) { throw "Expected an error when no drives are available." }

Remove-PSDrive -Name R
Write-Host "Install path tests passed."
