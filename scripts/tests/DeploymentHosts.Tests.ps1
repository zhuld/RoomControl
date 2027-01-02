$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$scripts = @(
    (Join-Path $root "install.ps1"),
    (Join-Path $root "publish.ps1"),
    (Join-Path $root "scripts\Deploy-RoomControl.ps1"),
    (Join-Path $root "scripts\InstallPaths.ps1")
)

foreach ($script in $scripts) {
    $bytes = [System.IO.File]::ReadAllBytes($script)
    if ($bytes.Length -lt 3 -or $bytes[0] -ne 0xEF -or $bytes[1] -ne 0xBB -or $bytes[2] -ne 0xBF) {
        throw "Windows PowerShell requires a UTF-8 BOM for $script."
    }

    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) {
        throw "PowerShell parsing failed for ${script}: $($errors[0].Message)"
    }
    if ($script -like "*\Deploy-RoomControl.ps1") {
        $deployAst = $ast
    }
}

$names = @("mediaServiceName", "gatewayServiceName", "realtimeServiceName", "schedulerServiceName")
$assignments = @($deployAst.EndBlock.Statements | Where-Object {
    $_ -is [System.Management.Automation.Language.AssignmentStatementAst] -and
    $_.Left -is [System.Management.Automation.Language.VariableExpressionAst] -and
    $_.Left.VariablePath.UserPath -in $names
})
if ($assignments.Count -ne $names.Count) {
    throw "Each module service name must be initialized in the normal deployment path."
}

$body = ($assignments | ForEach-Object { $_.Extent.Text }) -join "`n"
$getNames = [scriptblock]::Create("param(`$ServiceName)`n$body`n@(`$mediaServiceName, `$gatewayServiceName, `$realtimeServiceName, `$schedulerServiceName)")
$actual = @(& $getNames "CustomRoomControl")
$expected = @("CustomRoomControl.Media", "CustomRoomControl.Gateway", "CustomRoomControl.Realtime", "CustomRoomControl.Scheduler")
for ($i = 0; $i -lt $expected.Count; $i++) {
    if ($actual[$i] -ne $expected[$i]) {
        throw "Expected $($expected[$i]), got $($actual[$i])."
    }
}
Write-Host "Deployment host tests passed."