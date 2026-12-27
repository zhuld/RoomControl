# 测试遇到未处理错误时立即失败。
$ErrorActionPreference = "Stop"

# 检查源码是否包含预期文本；Text 是被检查内容，Expected 是必须出现的片段，Description 是失败说明。
function Assert-Contains {
    param([string]$Text, [string]$Expected, [string]$Description)
    if (-not $Text.Contains($Expected)) {
        throw "$Description`nExpected to contain: $Expected"
    }
}

# $deployScript 与 $installScript 分别指向被检查的离线部署脚本和源码安装入口。
$deployScript = Join-Path $PSScriptRoot "..\Deploy-RoomControl.ps1"
$installScript = Join-Path $PSScriptRoot "..\..\install.ps1"
# $deployText 与 $installText 是两个 PowerShell 脚本的 UTF-8 全文，供静态安全约束断言使用。
$deployText = Get-Content -LiteralPath $deployScript -Raw -Encoding UTF8
$installText = Get-Content -LiteralPath $installScript -Raw -Encoding UTF8

Assert-Contains $deployText 'NT AUTHORITY\LocalService' "Deploy script must default to LocalService"
Assert-Contains $deployText 'AllowPrivilegedServiceAccount' "Deploy script must support explicit LocalSystem opt-in"
Assert-Contains $deployText '-not $AllowPrivilegedServiceAccount' "Deploy script must reject LocalSystem by default"
Assert-Contains $deployText '$null -eq $serviceAccountSid' "Deploy script must reject unsupported custom accounts"
Assert-Contains $deployText '& icacls.exe $installPath /inheritance:r /grant:r' "Deploy script must restrict install directory ACL"
Assert-Contains $deployText '& icacls.exe $installPath /grant:r "$($grantTarget):(OI)(CI)RX" /C' "Service account must only receive read/execute access to program directory"
Assert-Contains $installText 'NT AUTHORITY\LocalService' "Source install script must default to LocalService"
Assert-Contains $installText 'AllowPrivilegedServiceAccount' "Source install script must forward privileged-account opt-in"
Assert-Contains $deployText 'ModuleControl     = [ordered]@{' "Service deployment must persist module control service names"
Assert-Contains $deployText 'CCLCSWRPWPDTLO' "Service account must receive limited service start/stop rights for status page controls"
Assert-Contains $deployText '& sc.exe sdset $targetService ($targetSddl + $targetAce)' "Deploy script must append the service control ACE to each module service"
if ($deployText.Contains("'depend='")) {
    throw "API service must not declare SCM dependencies on module services; otherwise sc stop for media/gateway is rejected."
}

$mappingStart = $deployText.IndexOf('$serviceAccountSid = switch ($serviceAccountName.ToLowerInvariant()) {')
$privilegedGateStart = $deployText.IndexOf('    if ($serviceAccountName.ToLowerInvariant() -in @(', $mappingStart)
$unsupportedGateStart = $deployText.IndexOf('    if ($null -eq $serviceAccountSid -and', $privilegedGateStart)
$aclGateStart = $deployText.IndexOf("    if (`$serviceAccountSid -ne 'S-1-5-18')", $unsupportedGateStart)
if ($mappingStart -lt 0 -or $privilegedGateStart -lt 0 -or $unsupportedGateStart -lt 0 -or $aclGateStart -lt 0) {
    throw "Cannot locate service account validation blocks."
}

$mappingBlock = [scriptblock]::Create(
    $deployText.Substring($mappingStart, $privilegedGateStart - $mappingStart) + "`n`$serviceAccountSid")
$privilegedGate = [scriptblock]::Create(
    $deployText.Substring($privilegedGateStart, $unsupportedGateStart - $privilegedGateStart))
$unsupportedGate = [scriptblock]::Create(
    $deployText.Substring($unsupportedGateStart, $aclGateStart - $unsupportedGateStart))

foreach ($serviceAccountName in @("LocalSystem", "NT AUTHORITY\LocalSystem", "SYSTEM")) {
    $serviceAccountSid = & $mappingBlock
    if ($serviceAccountSid -ne "S-1-5-18") {
        throw "Expected $serviceAccountName to map to the LocalSystem SID."
    }

    $AllowPrivilegedServiceAccount = $false
    $rejectedWithoutOptIn = $false
    try { & $privilegedGate } catch { $rejectedWithoutOptIn = $true }
    if (-not $rejectedWithoutOptIn) {
        throw "Expected $serviceAccountName to require privileged-account opt-in."
    }

    $AllowPrivilegedServiceAccount = $true
    & $privilegedGate
}

$serviceAccountName = "custom-service-account"
$serviceAccountSid = & $mappingBlock
$AllowPrivilegedServiceAccount = $true
$rejectedCustomAccount = $false
try { & $unsupportedGate } catch { $rejectedCustomAccount = $true }
if (-not $rejectedCustomAccount) {
    throw "Expected unsupported custom service accounts to remain rejected."
}
if ($deployText.Contains('else { $serviceAccountName }')) {
    throw "The unreachable custom-account ACL fallback must be removed."
}
