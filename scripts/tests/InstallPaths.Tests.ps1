# 测试遇到未处理错误时立即失败，避免继续产生误导性断言结果。
$ErrorActionPreference = "Stop"
# 加载被测安装路径函数，后续断言直接验证其目录推导逻辑。
. (Join-Path (Split-Path -Parent $PSScriptRoot) "InstallPaths.ps1")

# 比较 actual（实际值）与 expected（期望值）；Description 可标注断言失败原因。
function Assert-Equal($actual, $expected) {
    if ($actual -ne $expected) { throw "Expected '$expected', got '$actual'." }
}

# $drive 是当前临时目录所在盘符；$otherDrive 是为测试创建的虚拟 R: 盘符。
$drive = [System.IO.Path]::GetPathRoot($env:TEMP)
$otherDrive = "R:\"
if (Get-PSDrive -Name R -ErrorAction SilentlyContinue) { throw "Test drive R: is already in use." }
New-PSDrive -Name R -PSProvider FileSystem -Root $env:TEMP | Out-Null
# $script:inputs 为模拟 Read-Host 的输入队列，$script:readCount 记录已消费项数。
$script:inputs = @()
$script:readCount = 0
# 替换盘符枚举，固定测试选项；替换交互输入，按队列返回值并递增读取索引。
function Get-RoomControlAvailableDrives { @($drive, $otherDrive) }
# prompt 是被测路径函数传入的提示文本；此替身按调用次数从输入队列返回模拟答案。
function Read-Host($prompt) {
    # $value 是当前输入队列项，随后返回给路径选择逻辑。
    $value = $script:inputs[$script:readCount]
    $script:readCount++
    return $value
}

# 模拟无效编号、越界编号及最终有效编号，验证交互重试行为。
$script:inputs = @("invalid", "0", "2")
$paths = Get-RoomControlInstallPaths
Assert-Equal $script:readCount 3
# $root 是虚拟盘符下默认安装根目录，期望三个路径均从该根目录派生。
$root = Join-Path $otherDrive "RoomControl"
Assert-Equal $paths.InstallDir (Join-Path $root "Program")
Assert-Equal $paths.DataDir (Join-Path $root "Data")
Assert-Equal $paths.RecordingDir (Join-Path $root "Recordings")

# $customInstall、$customData 与 $customRecording 分别代表显式指定的程序、数据和录像目录。
$customInstall = Join-Path $drive "CustomProgram"
$customData = Join-Path $drive "CustomData"
$customRecording = Join-Path $drive "CustomRecordings"
# 使用自定义程序目录和数据目录验证不会询问盘符，并推导其所在盘符的默认录像目录。
$root = Join-Path $drive "RoomControl"
# 仅指定程序和录像目录时，验证数据目录仍按程序盘符推导。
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

# $failed 用于记录被测函数是否按预期拒绝含百分号的路径。
$failed = $false
try {
    Get-RoomControlInstallPaths -InstallDir $customInstall -DataDir $customData -RecordingDir (Join-Path $drive "bad%path") | Out-Null
}
catch { $failed = $true }
if (-not $failed) { throw "Expected an error for a recording directory containing percent." }

$percentInstall = Join-Path $drive "Custom%Program"
$percentData = Join-Path $drive "Custom%Data"
$paths = Get-RoomControlInstallPaths -InstallDir $percentInstall -DataDir $percentData -RecordingDir $customRecording
Assert-Equal $paths.InstallDir $percentInstall
Assert-Equal $paths.DataDir $percentData

# 替换可用盘符枚举为空列表，验证无盘可选时会明确报错。
function Get-RoomControlAvailableDrives { @() }
$failed = $false
try { Get-RoomControlInstallPaths | Out-Null } catch { $failed = $true }
if (-not $failed) { throw "Expected an error when no drives are available." }

# 测试结束后删除本测试创建的虚拟盘符。
Remove-PSDrive -Name R
Write-Host "Install path tests passed."
