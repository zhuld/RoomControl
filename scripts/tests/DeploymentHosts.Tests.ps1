$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$deployPath = Join-Path $root "scripts\Deploy-RoomControl.ps1"
$publishPath = Join-Path $root "publish.ps1"
$text = Get-Content -LiteralPath $deployPath -Raw -Encoding UTF8

function Get-Section([string]$start, [string]$end) {
    $from = $text.IndexOf($start)
    $to = $text.IndexOf($end, $from + $start.Length)
    if ($from -lt 0 -or $to -lt 0) { throw "Cannot find section: $start" }
    return $text.Substring($from, $to - $from)
}

foreach ($path in @($deployPath, $publishPath)) {
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes[0] -ne 0xEF -or $bytes[1] -ne 0xBB -or $bytes[2] -ne 0xBF) {
        throw "Windows PowerShell 5.1 requires a UTF-8 BOM: $path"
    }
    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw "Cannot parse ${path}: $errors" }
}

$modeBlock = [scriptblock]::Create((Get-Section '$gatewayRemote = $GatewayMode' '$RealtimeListenUrl =') +
    "`n@{ Gateway = `$gatewayRemote; Realtime = `$realtimeRemote; Scheduler = `$schedulerRemote }")
$keyBlock = [scriptblock]::Create((Get-Section '$schedulerHostSharedKey = $null' '$schedulerHostSettings = if ($schedulerRemote)'))
$currentSettings = $null
$script:keyGenerations = 0
function New-RoomControlRandomKey { $script:keyGenerations++; return 'unused-test-key' }
$schedulerRemote = $false
& $keyBlock
if ($script:keyGenerations -ne 0) { throw "In-process scheduler must not generate an unused key" }
$schedulerRemote = $true
& $keyBlock
if ($script:keyGenerations -ne 1) { throw "Remote scheduler must generate a key when missing" }
$currentSettings = [pscustomobject]@{ SchedulerHost = [pscustomobject]@{ SharedKey = ('x' * 32) } }
& $keyBlock
if ($script:keyGenerations -ne 1) { throw "Remote scheduler must reuse an existing valid key" }

$schedulerBlock = [scriptblock]::Create((Get-Section '$schedulerHostSettings = if ($schedulerRemote)' '# $gatewaySettings') +
    "`n`$schedulerHostSettings")
foreach ($GatewayMode in @("Remote", "InProcess")) {
    $mode = & $modeBlock
    $schedulerRemote = $mode.Scheduler
    $SchedulerListenUrl = "http://127.0.0.1:5094"
    $schedulerHostSharedKey = "test-key-not-used-by-a-running-host"
    $settings = & $schedulerBlock
    if (-not $mode.Realtime -or $mode.Scheduler -ne ($GatewayMode -eq "Remote")) {
        throw "Incorrect host modes for $GatewayMode"
    }
    if ($GatewayMode -eq "Remote" -and ($settings.Mode -ne "Remote" -or $settings.Endpoint -ne $SchedulerListenUrl)) {
        throw "Remote scheduler configuration is incomplete"
    }
    if ($GatewayMode -eq "InProcess" -and ($settings.Mode -ne "InProcess" -or $settings.Contains("Endpoint"))) {
        throw "In-process scheduler configuration is incorrect"
    }
}

$configStart = $text.LastIndexOf('if ($InstallAsService)', $text.IndexOf('    $productionSettings = [ordered]@{'))
$configEnd = $text.IndexOf('if (-not $gatewayRemote -and $gatewayServiceWasInstalled)', $configStart)
$configBlock = [scriptblock]::Create($text.Substring($configStart, $configEnd - $configStart) + "`n`$productionSettings")
$databasePath = "C:\test\roomcontrol.db"
$mediaConnectionString = "Data Source=C:\test\media.db"
$DataDir = "C:\test"
$currentSettings = [pscustomobject]@{ Custom = "preserved" }
$cameraSettings = @{}
$mediaHostSettings = @{ Mode = "InProcess" }
$gatewaySettings = @{ Mode = "InProcess" }
$realtimeHostSettings = @{ Mode = "Remote"; SharedKey = "realtime-key" }
$adminUsername = "admin"
$requireHttpsValue = $false
$allowInsecureHttpValue = $false
$allowedOriginValues = @()
$knownProxyValues = @()
$siteTimeZone = "UTC"
$ServiceName = "TestApi"
$mediaServiceName = "TestMedia"
$gatewayServiceName = "TestGateway"
$realtimeServiceName = "TestRealtime"
$schedulerServiceName = "TestScheduler"
foreach ($schedulerMode in @("InProcess", "Remote")) {
    $schedulerHostSettings = @{ Mode = $schedulerMode }
    foreach ($InstallAsService in @($false, $true)) {
        $production = & $configBlock
        if ($production.RealtimeHost.Mode -ne "Remote" -or $production.SchedulerHost.Mode -ne $schedulerMode) {
            throw "Production configuration omitted host modes, service deployment: $InstallAsService"
        }
        if (-not $InstallAsService -and $production.Custom -ne "preserved") {
            throw "Console deployment did not preserve existing settings"
        }
    }
}

$runtimeBlock = [scriptblock]::Create((Get-Section 'if ($LASTEXITCODE -ne 0 -or -not ($runtimeList' '$restoreServiceOnFailure = $false'))
$LASTEXITCODE = 0
$runtimeList = @("Microsoft.AspNetCore.App 10.0.0", "Microsoft.WindowsDesktop.App 10.0.0")
& $runtimeBlock
$runtimeList = @("Microsoft.AspNetCore.App 10.0.0")
$rejected = $false
try { & $runtimeBlock } catch { $rejected = $true }
if (-not $rejected) { throw "Missing Windows Desktop runtime was not rejected" }

$lifecycleBlock = [scriptblock]::Create((Get-Section "`n`$existingService = Get-Service -Name `$ServiceName" '# $apiDllPath') +
    "`n@{ Realtime = `$restartExistingRealtimeService; Scheduler = `$restartExistingSchedulerService }")
$ServiceName = "TestApi"
$mediaServiceName = "TestMedia"
$gatewayServiceName = "TestGateway"
$realtimeServiceName = "TestRealtime"
$schedulerServiceName = "TestScheduler"
$InstallAsService = $false
$mediaRemote = $true
$gatewayRemote = $true
$schedulerRemote = $true
$script:stopped = [System.Collections.Generic.List[string]]::new()
$script:services = @{}
foreach ($name in @($ServiceName, $mediaServiceName, $gatewayServiceName, $realtimeServiceName, $schedulerServiceName)) {
    $service = [pscustomobject]@{ Name = $name; Status = "Running"; StartType = "Automatic" }
    $service | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value { param($status, $timeout) }
    $script:services[$name] = $service
}
function Get-Service { [CmdletBinding()] param([string]$Name) return $script:services[$Name] }
function Stop-Service {
    [CmdletBinding()] param([string]$Name, [switch]$Force)
    $script:stopped.Add($Name)
    $script:services[$Name].Status = "Stopped"
}
$result = & $lifecycleBlock
if (($script:stopped -join ",") -ne "TestApi,TestScheduler,TestRealtime,TestMedia,TestGateway" -or
    -not $result.Realtime -or -not $result.Scheduler) {
    throw "Upgrade did not stop and mark all running hosts for restoration"
}
$script:stopped.Clear()
$gatewayRemote = $false
$schedulerRemote = $false
$rejected = $false
try { & $lifecycleBlock } catch { $rejected = $true }
if (-not $rejected -or $script:stopped.Count -ne 0) {
    throw "Unsafe service mode switch must be rejected before stopping services"
}

$trapBlock = [scriptblock]::Create((Get-Section '$restoreServiceOnFailure = $false' 'function Read-AdminCredential') + @'
$restoreServiceOnFailure = $true
$restoreMediaServiceOnFailure = $true
$restoreGatewayServiceOnFailure = $true
$restoreRealtimeServiceOnFailure = $true
$restoreSchedulerServiceOnFailure = $true
$WarningPreference = "SilentlyContinue"
throw "simulated deployment failure"
'@)
$script:started = [System.Collections.Generic.List[string]]::new()
function Start-Service {
    [CmdletBinding()] param([string]$Name)
    $script:started.Add($Name)
    $script:services[$Name].Status = "Running"
}
function Set-Service {
    [CmdletBinding()] param([string]$Name, [string]$StartupType)
    $script:services[$Name].StartType = $StartupType
}
try { & $trapBlock } catch { }
if (($script:started -join ",") -ne "TestGateway,TestMedia,TestRealtime,TestScheduler,TestApi") {
    throw "Failed deployment did not restore stopped services in dependency order"
}
$disableBlock = Get-Section 'if (-not $gatewayRemote -and $gatewayServiceWasInstalled)' '[System.IO.File]::WriteAllText('
$rollbackStartTypesBlock = [scriptblock]::Create((Get-Section '$restoreServiceOnFailure = $false' 'function Read-AdminCredential') +
    "`n" + $disableBlock + "`nthrow 'simulated configuration write failure'")
$gatewayServiceWasInstalled = $true
$schedulerServiceWasInstalled = $true
$gatewayServiceStartType = "Automatic"
$schedulerServiceStartType = "Manual"
$gatewayRemote = $false
$schedulerRemote = $false
$script:services[$gatewayServiceName].StartType = "Automatic"
$script:services[$schedulerServiceName].StartType = "Manual"
$WarningPreference = "SilentlyContinue"
try { & $rollbackStartTypesBlock } catch { }
$WarningPreference = "Continue"
if ($script:services[$gatewayServiceName].StartType -ne "Automatic" -or
    $script:services[$schedulerServiceName].StartType -ne "Manual") {
    throw "Failed configuration write did not restore service startup types"
}

$rollbackBlock = [scriptblock]::Create((Get-Section '$rollbackContent = @"' 'Set-Content -Path $rollbackScript') +
    "`n`$rollbackContent")
$quotedServiceName = "Test''Api"
$quotedMediaServiceName = "TestMedia"
$quotedGatewayServiceName = "TestGateway"
$quotedRealtimeServiceName = "TestRealtime"
$quotedSchedulerServiceName = "TestScheduler"
$gatewayServiceWasInstalled = $true
$gatewayServiceWasRunning = $true
$gatewayServiceStartType = "Automatic"
$realtimeServiceWasInstalled = $true
$realtimeServiceWasRunning = $true
$realtimeServiceStartType = "Automatic"
$schedulerServiceWasInstalled = $true
$schedulerServiceWasRunning = $true
$schedulerServiceStartType = "Automatic"
$rollback = & $rollbackBlock
$tokens = $null
$errors = $null
[void][System.Management.Automation.Language.Parser]::ParseInput($rollback, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0 -or -not $rollback.Contains("'Test''Api'") -or
    -not $rollback.Contains("Set-Service -Name 'TestScheduler' -StartupType 'Automatic'")) {
    throw "Generated rollback script is invalid or does not preserve service configuration: $errors"
}

$startBlock = [scriptblock]::Create((Get-Section '$mediaHostStartLines = ""' 'Set-Content -Path $startScript') +
    "`n`$startScriptContent")
$quotedDataDir = "C:\test"
$quotedListenUrl = "http://127.0.0.1:5000"
$quotedAdminUsername = "admin"
foreach ($schedulerRemote in @($false, $true)) {
    $mediaRemote = $false
    $gatewayRemote = $schedulerRemote
    $startContent = & $startBlock
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($startContent, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0 -or
        $startContent.Contains('schedulerhost\RoomControl.Scheduler.Host.dll') -ne $schedulerRemote) {
        throw "Generated start script has invalid syntax or scheduler mode: $errors"
    }
}
$helper = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Start-CompanionProcess'
}, $true).Extent.Text
& {
    param($definition)
    . ([scriptblock]::Create($definition))
    $script:launchArguments = $null
    $script:existingCommand = $null
    function Test-Path { param($LiteralPath) return $true }
    function Get-CimInstance {
        param($ClassName)
        if ($script:existingCommand) { [pscustomobject]@{ CommandLine = $script:existingCommand } }
    }
    function Start-Process {
        param($FilePath, $ArgumentList, $WorkingDirectory, $WindowStyle)
        $script:launchArguments = $ArgumentList
    }
    $dll = 'C:\Program Files\RoomControl\schedulerhost\RoomControl.Scheduler.Host.dll'
    Start-CompanionProcess $dll 'C:\Program Files\RoomControl\schedulerhost'
    if ($script:launchArguments -ne ('"' + $dll + '"')) { throw "Host DLL path was not quoted" }
    $script:launchArguments = $null
    $script:existingCommand = 'dotnet "' + $dll + '"'
    Start-CompanionProcess $dll 'C:\Program Files\RoomControl\schedulerhost'
    if ($null -ne $script:launchArguments) { throw "An existing host was started twice" }
} $helper
Write-Host "Deployment host tests passed."
