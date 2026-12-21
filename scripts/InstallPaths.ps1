function Get-RoomControlAvailableDrives {
    [System.IO.DriveInfo]::GetDrives() | Where-Object { $_.IsReady } | Sort-Object Name |
        ForEach-Object { $_.Name }
}

function Get-RoomControlInstallPaths {
    param(
        [string]$InstallDir,
        [string]$DataDir,
        [string]$RecordingDir
    )

    if ([string]::IsNullOrWhiteSpace($InstallDir) -or [string]::IsNullOrWhiteSpace($DataDir)) {
        $drives = @(Get-RoomControlAvailableDrives)
        if ($drives.Count -eq 0) {
            throw "未找到可用的磁盘，请检查磁盘连接后重试。"
        }
        Write-Host "请选择安装盘符："
        for ($i = 0; $i -lt $drives.Count; $i++) {
            Write-Host ("  {0}. {1}" -f ($i + 1), $drives[$i])
        }
        do {
            $selection = Read-Host "输入磁盘编号"
            if ($null -eq $selection) { throw "未选择安装盘符，安装已取消。" }
            $number = 0
            $valid = [int]::TryParse($selection, [ref]$number) -and $number -ge 1 -and $number -le $drives.Count
            if (-not $valid) { Write-Host "无效的磁盘编号，请重新输入。" }
        } while (-not $valid)
        $root = Join-Path $drives[$number - 1] "RoomControl"
    }
    elseif ([string]::IsNullOrWhiteSpace($RecordingDir)) {
        $driveRoot = [System.IO.Path]::GetPathRoot([System.IO.Path]::GetFullPath($InstallDir))
        $root = Join-Path $driveRoot "RoomControl"
    }

    if ([string]::IsNullOrWhiteSpace($InstallDir)) { $InstallDir = Join-Path $root "Program" }
    if ([string]::IsNullOrWhiteSpace($DataDir)) { $DataDir = Join-Path $root "Data" }
    if ([string]::IsNullOrWhiteSpace($RecordingDir)) { $RecordingDir = Join-Path $root "Recordings" }
    return @{
        InstallDir = $InstallDir
        DataDir = $DataDir
        RecordingDir = $RecordingDir
    }
}
