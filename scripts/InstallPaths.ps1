function Get-RoomControlAvailableDrives {
    # 返回系统中已准备就绪的盘符，按盘符名称排序以便交互选项稳定。
    [System.IO.DriveInfo]::GetDrives() | Where-Object { $_.IsReady } | Sort-Object Name |
        ForEach-Object { $_.Name }
}

function Get-RoomControlInstallPaths {
    # 解析程序、数据及录像目录；未提供必需路径时按用户选择的磁盘设置默认目录。
    param(
        # $InstallDir 是程序文件目录；空值时从所选磁盘推导。
        [string]$InstallDir,
        # $DataDir 是持久数据目录；空值时从默认安装根目录推导。
        [string]$DataDir,
        # $RecordingDir 是录像目录；空值时从默认安装根目录推导。
        [string]$RecordingDir
    )

    if ($RecordingDir -match '%') {
        throw "录像目录不能包含百分号（%）。"
    }

    if ([string]::IsNullOrWhiteSpace($InstallDir) -or [string]::IsNullOrWhiteSpace($DataDir)) {
        # $drives 是可供选择的就绪盘符列表。
        $drives = @(Get-RoomControlAvailableDrives)
        if ($drives.Count -eq 0) {
            throw "未找到可用的磁盘，请检查磁盘连接后重试。"
        }
        Write-Host "请选择安装盘符："
        # $i 是显示盘符列表时使用的从零开始的数组索引。
        for ($i = 0; $i -lt $drives.Count; $i++) {
            Write-Host ("  {0}. {1}" -f ($i + 1), $drives[$i])
        }
        do {
            # $selection 是用户输入的盘符选项文本。
            $selection = Read-Host "输入磁盘编号"
            if ($null -eq $selection) { throw "未选择安装盘符，安装已取消。" }
            # $number 接收解析后的选项编号，$valid 表示编号是否为列表内的有效正整数。
            $number = 0
            $valid = [int]::TryParse($selection, [ref]$number) -and $number -ge 1 -and $number -le $drives.Count
            if (-not $valid) { Write-Host "无效的磁盘编号，请重新输入。" }
        } while (-not $valid)
        # $root 是所选盘符下的 RoomControl 默认目录。
        $root = Join-Path $drives[$number - 1] "RoomControl"
    }
    elseif ([string]::IsNullOrWhiteSpace($RecordingDir)) {
        # $driveRoot 是自定义程序目录所在盘符的根路径，用来推导默认录像目录。
        $driveRoot = [System.IO.Path]::GetPathRoot([System.IO.Path]::GetFullPath($InstallDir))
        $root = Join-Path $driveRoot "RoomControl"
    }

    # 对未指定的路径分别填入程序、数据库数据和录像的默认子目录。
    if ([string]::IsNullOrWhiteSpace($InstallDir)) { $InstallDir = Join-Path $root "Program" }
    if ([string]::IsNullOrWhiteSpace($DataDir)) { $DataDir = Join-Path $root "Data" }
    if ([string]::IsNullOrWhiteSpace($RecordingDir)) { $RecordingDir = Join-Path $root "Recordings" }
    return @{
        InstallDir = $InstallDir
        DataDir = $DataDir
        RecordingDir = $RecordingDir
    }
}
