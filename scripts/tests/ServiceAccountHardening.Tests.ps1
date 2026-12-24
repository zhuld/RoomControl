$ErrorActionPreference = "Stop"

function Assert-Contains {
    param([string]$Text, [string]$Expected, [string]$Description)
    if (-not $Text.Contains($Expected)) {
        throw "$Description`nExpected to contain: $Expected"
    }
}

$deployScript = Join-Path $PSScriptRoot "..\Deploy-RoomControl.ps1"
$installScript = Join-Path $PSScriptRoot "..\..\install.ps1"
$deployText = Get-Content -LiteralPath $deployScript -Raw -Encoding UTF8
$installText = Get-Content -LiteralPath $installScript -Raw -Encoding UTF8

Assert-Contains $deployText 'NT AUTHORITY\LocalService' "Deploy script must default to LocalService"
Assert-Contains $deployText 'AllowPrivilegedServiceAccount' "Deploy script must support explicit LocalSystem opt-in"
Assert-Contains $deployText '-not $AllowPrivilegedServiceAccount' "Deploy script must reject LocalSystem by default"
Assert-Contains $deployText '$null -eq $serviceAccountSid' "Deploy script must reject unsupported custom accounts"
Assert-Contains $installText 'NT AUTHORITY\LocalService' "Source install script must default to LocalService"
Assert-Contains $installText 'AllowPrivilegedServiceAccount' "Source install script must forward privileged-account opt-in"
