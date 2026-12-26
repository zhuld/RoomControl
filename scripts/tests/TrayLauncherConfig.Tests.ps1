# 以下变量由从部署脚本动态提取的代码块读取；抑制规则避免静态分析误报这些测试夹具。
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

# 测试遇到未处理错误时立即失败。
$ErrorActionPreference = "Stop"
# $root 是本测试独占的临时目录；保存两个环境变量原值以便 finally 中恢复。
$root = Join-Path $env:TEMP ("roomcontrol-launcher-test-" + [guid]::NewGuid().ToString("N"))
$originalRecordingStorage = $env:RecordingStorage__Root
$originalCameraRecording = $env:Camera__RecordingRoot
$env:RecordingStorage__Root = ""
$env:Camera__RecordingRoot = ""
# $installPath 与 $dataPath 模拟程序目录和数据目录；提取的配置代码使用对应部署变量。
$installPath = Join-Path $root "program"
$dataPath = Join-Path $root "data"
# $InstallDir 是传给部署片段的程序目录；$hasExistingDatabase 表示测试初始模拟升级情形。
$InstallDir = $installPath
$hasExistingDatabase = $true
# $listenPort 与 $listenHost 是托盘配置中模拟的 API 监听端口和主机。
$listenPort = 5000
$listenHost = "127.0.0.1"
# $adminUsername、$InstallAsService 和 $currentUser 是部署片段读取的管理员名、服务模式标志及当前用户名夹具。
$adminUsername = "admin"
$InstallAsService = $false
$currentUser = "test-user"
# $RecordingDir 是部署所用默认录像目录；此阶段的测试标志模拟升级配置。
$RecordingDir = Join-Path $root "default-recordings"
$usingDefaultRecordingDir = $false
# $cameraSettings 与 $currentSettings 模拟已加载的相机设置和现有生产配置对象。
$cameraSettings = @{ RecordingRoot = "" }
$currentSettings = $null

# 替代 icacls.exe，记录目标路径并设置成功退出码，以免测试修改真实 ACL。
function icacls.exe {
    # $args[0] 是被测部署代码传给 ACL 命令的目标；$script:aclTarget 用于后续断言。
    $script:aclTarget = $args[0]
    $global:LASTEXITCODE = 0
}

# $deployScript 指向被测脚本；$source 保存其文本，用于按注释标记提取两段部署逻辑。
$deployScript = Join-Path (Split-Path -Parent $PSScriptRoot) "Deploy-RoomControl.ps1"
$source = [System.IO.File]::ReadAllText($deployScript)
# $start、$end 是第一段托盘配置代码在源文本中的边界索引；$writeConfig 是编译后的代码块。
$start = $source.IndexOf('# 托盘配置的安装目录')
$end = $source.IndexOf('# 创建所有用户可见的开始菜单快捷方式', $start)
if ($start -lt 0 -or $end -lt 0) { throw "Cannot locate launcher configuration block." }
$writeConfig = [scriptblock]::Create($source.Substring($start, $end - $start))
# 重新计算 $start、$end 作为录像配置代码块边界，$writeRecordingConfig 保存提取结果。
$start = $source.IndexOf('# 保留已有托盘设置；只在当前部署使用默认录像目录时补全缺失的配置。')
$end = $source.IndexOf('$mediaMtxSettings = [ordered]@{', $start)
if ($start -lt 0 -or $end -lt 0) { throw "Cannot locate launcher recording configuration block." }
$writeRecordingConfig = [scriptblock]::Create($source.Substring($start, $end - $start))

try {
    # 创建模拟安装目录，并写入旧版 launcher.json，以验证新配置不会误用旧格式设置。
    New-Item -ItemType Directory -Force -Path $installPath | Out-Null
    # $previousSettings 模拟旧版托盘设置；$legacyInstallPath 是旧版配置文件的位置。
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
    # $configPath 是新托盘 JSON 路径；$config 是执行部署配置逻辑后的解析结果。
    $configPath = Join-Path $installPath "RoomControl.Tray.json"
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($null -ne $config.PSObject.Properties['adminUser']) {
        throw "Administrator username must not be stored in tray settings."
    }
    if ($config.recordingRoot -ne "" -or $config.autoStartWithWindows -or -not $config.startPlatformOnTrayLaunch) {
        throw "Legacy configuration must not be used."
    }
    if ($script:aclTarget -ne $configPath) { throw "Permission grant must target the configuration file." }

    # 以旧格式内容覆盖新配置后重跑逻辑，检查升级时旧设置会被正确迁移。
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
    # $upgraded 保存重新生成的配置，用于确认已有程序目录配置被保留。
    $upgraded = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($upgraded.recordingRoot -ne (Join-Path $root "new-recordings")) {
        throw "Program-directory configuration was not preserved."
    }

    # 模拟无数据库的新安装并设置默认录像目录，$fresh 应写入新安装默认值。
    $hasExistingDatabase = $false
    $usingDefaultRecordingDir = $true
    . $writeConfig
    . $writeRecordingConfig
    $fresh = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($fresh.recordingRoot -ne $RecordingDir) { throw "Fresh installation did not write the default recording directory." }

    # 设置环境级录像根目录，$environmentConfigured 用于确认托盘配置不会覆盖它。
    $env:RecordingStorage__Root = Join-Path $root "environment-recordings"
    . $writeConfig
    . $writeRecordingConfig
    $environmentConfigured = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($environmentConfigured.recordingRoot -ne "") { throw "Environment recording configuration was overridden." }
    $env:RecordingStorage__Root = ""

    # $baseSettingsPath 指向基础 appsettings；为其配置录像目录后验证不会覆盖该设置。
    $baseSettingsPath = Join-Path $installPath "appsettings.json"
    @{ RecordingStorage = @{ Root = (Join-Path $root "configured-recordings") } } |
        ConvertTo-Json | Set-Content -LiteralPath $baseSettingsPath -Encoding UTF8
    . $writeConfig
    . $writeRecordingConfig
    # $baseConfigured 是基础配置存在时生成的托盘配置结果。
    $baseConfigured = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($baseConfigured.recordingRoot -ne "") { throw "Base recording configuration was overridden." }

    # 模拟既有数据库升级：清除基础设置，确认原本默认的录像目录会补入托盘配置。
    $hasExistingDatabase = $true
    $usingDefaultRecordingDir = $false
    Remove-Item -LiteralPath $baseSettingsPath
    $cameraSettings.RecordingRoot = $RecordingDir
    [System.IO.File]::WriteAllText($configPath, (@{
        installDir = $installPath; dataDir = $dataPath
    } | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    # $defaultUpgrade 保存升级后补齐默认录像目录的托盘配置。
    $defaultUpgrade = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($defaultUpgrade.recordingRoot -ne $RecordingDir) { throw "Existing default recording directory was not added." }

    # $currentSettings 模拟生产配置已指定录像路径的情形；托盘配置应保持空值以遵从生产配置。
    $currentSettings = @{ RecordingStorage = @{ Root = (Join-Path $root "production-recordings") } } | ConvertTo-Json | ConvertFrom-Json
    [System.IO.File]::WriteAllText($configPath, (@{
        installDir = $installPath; dataDir = $dataPath
    } | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    # $productionConfigured 验证现有生产录像配置优先于托盘默认值。
    $productionConfigured = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($productionConfigured.recordingRoot -ne "") { throw "Production recording configuration was overridden." }
    $currentSettings = $null

    # $cameraSettings 改为自定义录像路径，验证升级时不会将其替换为默认目录。
    $cameraSettings.RecordingRoot = Join-Path $root "custom-recordings"
    [System.IO.File]::WriteAllText($configPath, (@{
        installDir = $installPath; dataDir = $dataPath
    } | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    # $existingWithoutRecordingRoot 检查没有 recordingRoot 字段的旧配置在升级后仍不被错误覆盖。
    $existingWithoutRecordingRoot = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($existingWithoutRecordingRoot.recordingRoot -ne "") { throw "Existing recording fallback was overridden." }

    $existingWithoutRecordingRoot.recordingRoot = ""
    $cameraSettings.RecordingRoot = $RecordingDir
    [System.IO.File]::WriteAllText($configPath, ($existingWithoutRecordingRoot | ConvertTo-Json))
    . $writeConfig
    . $writeRecordingConfig
    # $legacyBlank 验证旧配置显式空字符串的值会原样保留，不自动填入默认目录。
    $legacyBlank = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
    if ($legacyBlank.recordingRoot -ne "") { throw "An explicitly empty recording directory was not preserved." }
    Write-Output "Tray launcher configuration tests passed."
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    $env:RecordingStorage__Root = $originalRecordingStorage
    $env:Camera__RecordingRoot = $originalCameraRecording
}
