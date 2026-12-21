# Variables are consumed by the dynamically extracted deployment script blocks.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'InstallDir')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'hasExistingDatabase')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'listenPort')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'listenHost')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'adminUsername')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'InstallAsService')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'currentUser')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'usingDefaultRecordingDir')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseDeclaredVarsMoreThanAssignments', 'currentSettings')]
param()

$ErrorActionPreference = "Stop"
$root = Join-Path $env:TEMP ("roomcontrol-launcher-test-" + [guid]::NewGuid().ToString("N"))
$originalRecordingStorage = $env:RecordingStorage__Root
$originalCameraRecording = $env:Camera__RecordingRoot
$env:RecordingStorage__Root = ""
$env:Camera__RecordingRoot = ""
$installPath = Join-Path $root "program"
$dataPath = Join-Path $root "data"
$InstallDir = $installPath
$hasExistingDatabase = $true
$listenPort = 5000
$listenHost = "127.0.0.1"
$adminUsername = "admin"
$InstallAsService = $false
$currentUser = "test-user"
$RecordingDir = Join-Path $root "default-recordings"
$usingDefaultRecordingDir = $false
$cameraSettings = @{ RecordingRoot = "" }
$currentSettings = $null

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
$start = $source.IndexOf('# 保留已有托盘设置；只在当前部署使用默认录像目录时补全缺失的配置。')
$end = $source.IndexOf('$mediaMtxSettings = [ordered]@{', $start)
if ($start -lt 0 -or $end -lt 0) { throw "Cannot locate launcher recording configuration block." }
$writeRecordingConfig = [scriptblock]::Create($source.Substring($start, $end - $start))

try {
    New-Item -ItemType Directory -Force -Path $installPath | Out-Null
    $previousSettings = @{
        installDir = $installPath
        dataDir = $dataPath
        recordingRoot = (Join-Path $root "recordings")
        autoStartWithWindows = $true
        startPlatformOnTrayLaunch = $false
    } | ConvertTo-Json
    $legacyInstallPath = Join-Path $installPath "launcher.json"
    [System.IO.File]::WriteAllText($legacyInstallPath, $previousSettings)

    . $writeConfig
    . $writeRecordingConfig
    $configPath = Join-Path $installPath "RoomControl.Tray.json"
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($null -ne $config.PSObject.Properties['adminUser']) {
        throw "Administrator username must not be stored in tray settings."
    }
    if ($config.recordingRoot -ne "" -or $config.autoStartWithWindows -or -not $config.startPlatformOnTrayLaunch) {
        throw "Legacy configuration must not be used."
    }
    if ($script:aclTarget -ne $configPath) { throw "Permission grant must target the configuration file." }

    [System.IO.File]::WriteAllText($configPath, $previousSettings)
    . $writeConfig
    . $writeRecordingConfig
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($config.recordingRoot -ne (Join-Path $root "recordings") -or
        -not $config.autoStartWithWindows -or $config.startPlatformOnTrayLaunch) {
        throw "Existing configuration was not preserved."
    }

    $config.recordingRoot = Join-Path $root "new-recordings"
    [System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    $upgraded = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($upgraded.recordingRoot -ne (Join-Path $root "new-recordings")) {
        throw "Program-directory configuration was not preserved."
    }

    $hasExistingDatabase = $false
    $usingDefaultRecordingDir = $true
    . $writeConfig
    . $writeRecordingConfig
    $fresh = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($fresh.recordingRoot -ne $RecordingDir) { throw "Fresh installation did not write the default recording directory." }

    $env:RecordingStorage__Root = Join-Path $root "environment-recordings"
    . $writeConfig
    . $writeRecordingConfig
    $environmentConfigured = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($environmentConfigured.recordingRoot -ne "") { throw "Environment recording configuration was overridden." }
    $env:RecordingStorage__Root = ""

    $baseSettingsPath = Join-Path $installPath "appsettings.json"
    @{ RecordingStorage = @{ Root = (Join-Path $root "configured-recordings") } } |
        ConvertTo-Json | Set-Content -LiteralPath $baseSettingsPath -Encoding UTF8
    . $writeConfig
    . $writeRecordingConfig
    $baseConfigured = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($baseConfigured.recordingRoot -ne "") { throw "Base recording configuration was overridden." }

    $hasExistingDatabase = $true
    $usingDefaultRecordingDir = $false
    Remove-Item -LiteralPath $baseSettingsPath
    $cameraSettings.RecordingRoot = $RecordingDir
    [System.IO.File]::WriteAllText($configPath, (@{
        installDir = $installPath; dataDir = $dataPath
    } | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    $defaultUpgrade = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($defaultUpgrade.recordingRoot -ne $RecordingDir) { throw "Existing default recording directory was not added." }

    $currentSettings = @{ RecordingStorage = @{ Root = (Join-Path $root "production-recordings") } } | ConvertTo-Json | ConvertFrom-Json
    [System.IO.File]::WriteAllText($configPath, (@{
        installDir = $installPath; dataDir = $dataPath
    } | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    $productionConfigured = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($productionConfigured.recordingRoot -ne "") { throw "Production recording configuration was overridden." }
    $currentSettings = $null

    $cameraSettings.RecordingRoot = Join-Path $root "custom-recordings"
    [System.IO.File]::WriteAllText($configPath, (@{
        installDir = $installPath; dataDir = $dataPath
    } | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    $existingWithoutRecordingRoot = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($existingWithoutRecordingRoot.recordingRoot -ne "") { throw "Existing recording fallback was overridden." }

    $existingWithoutRecordingRoot.recordingRoot = ""
    $cameraSettings.RecordingRoot = $RecordingDir
    [System.IO.File]::WriteAllText($configPath, ($existingWithoutRecordingRoot | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    $legacyBlank = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($legacyBlank.recordingRoot -ne "") { throw "An explicitly empty recording directory was not preserved." }
    Write-Output "Tray launcher configuration tests passed."
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    $env:RecordingStorage__Root = $originalRecordingStorage
    $env:Camera__RecordingRoot = $originalCameraRecording
}
