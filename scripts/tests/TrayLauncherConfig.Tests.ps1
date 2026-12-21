$ErrorActionPreference = "Stop"
$root = Join-Path $env:TEMP ("roomcontrol-launcher-test-" + [guid]::NewGuid().ToString("N"))
$originalProgramData = $env:ProgramData
$originalLocalAppData = $env:LOCALAPPDATA
$env:ProgramData = Join-Path $root "programdata"
$env:LOCALAPPDATA = Join-Path $root "localappdata"
$installPath = Join-Path $root "program"
$dataPath = Join-Path $root "data"
$InstallDir = $installPath
$hasExistingDatabase = $true
$listenPort = 5000
$listenHost = "127.0.0.1"
$adminUsername = "admin"
$InstallAsService = $false
$currentUser = "test-user"

function icacls.exe {
    $script:aclTarget = $args[0]
    $global:LASTEXITCODE = 0
}

$deployScript = Join-Path (Split-Path -Parent $PSScriptRoot) "Deploy-RoomControl.ps1"
$source = [System.IO.File]::ReadAllText($deployScript)
$start = $source.IndexOf('# 托盘配置的安装目录')
$end = $source.IndexOf('# 创建所有用户可见的开始菜单快捷方式', $start)
if ($start -lt 0 -or $end -lt 0) { throw "Cannot locate launcher configuration block." }
$writeConfig = [scriptblock]::Create($source.Substring($start, $end - $start))

try {
    New-Item -ItemType Directory -Force -Path $installPath, $env:ProgramData, $env:LOCALAPPDATA | Out-Null
    $machinePath = Join-Path $env:ProgramData "RoomControl\launcher.json"
    $localPath = Join-Path $env:LOCALAPPDATA "RoomControl\launcher.json"
    New-Item -ItemType Directory -Force -Path (Split-Path $machinePath), (Split-Path $localPath) | Out-Null
    $legacy = @{
        installDir = $installPath
        dataDir = $dataPath
        recordingRoot = (Join-Path $root "recordings")
        autoStartWithWindows = $true
        startPlatformOnTrayLaunch = $false
    } | ConvertTo-Json
    [System.IO.File]::WriteAllText($machinePath, $legacy.Replace("recordings", "old-recordings"))
    [System.IO.File]::WriteAllText($localPath, $legacy)
    (Get-Item $localPath).LastWriteTimeUtc = (Get-Date).ToUniversalTime().AddMinutes(1)

    . $writeConfig
    $configPath = Join-Path $installPath "launcher.json"
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($config.recordingRoot -ne (Join-Path $root "recordings") -or
        -not $config.autoStartWithWindows -or $config.startPlatformOnTrayLaunch) {
        throw "Legacy configuration was not preserved."
    }
    if ($script:aclTarget -ne $configPath) { throw "Permission grant must target the configuration file." }

    $config.recordingRoot = Join-Path $root "new-recordings"
    [System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
    . $writeConfig
    $upgraded = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($upgraded.recordingRoot -ne (Join-Path $root "new-recordings")) {
        throw "Program-directory configuration was overwritten by a legacy file."
    }
    Write-Host "Tray launcher configuration tests passed."
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    $env:ProgramData = $originalProgramData
    $env:LOCALAPPDATA = $originalLocalAppData
}
