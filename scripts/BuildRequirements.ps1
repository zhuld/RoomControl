# 源码构建与打包共用的工具检查：缺少依赖时立即提示，避免后续命令才失败。
function Assert-BuildRequirements {
    # $name 是逐项检测的命令名；dotnet、npm 与 node 缺一不可。
    # 检查本地构建工具存在且版本满足仓库前端与后端项目要求。
    foreach ($name in @("dotnet", "npm", "node")) {
        if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
            throw "未找到命令 $name。请先安装对应的开发工具后重试。"
        }
    }

    # 从已安装 SDK 中取最高主版本，确保项目可用 .NET 10 编译。
    # $dotnetVersion 保存 SDK 列表中的最高主版本号；管道中的 $_ 是当前 SDK 行。
    $dotnetVersion = (& dotnet --list-sdks | ForEach-Object {
        if ($_ -match '^(\d+)\.') { [int]$Matches[1] }
    } | Measure-Object -Maximum).Maximum
    if ($null -eq $dotnetVersion -or $dotnetVersion -lt 10) {
        throw "需要 .NET 10 SDK。请安装后重新运行此脚本。"
    }

    # node --version 的主、次版本用于匹配项目所需的最低 Node.js 20.19。
    # $nodeVersionOutput 是 node 返回的版本文本，随后用正则提取其主、次版本号。
    $nodeVersionOutput = & node --version
    if ($LASTEXITCODE -ne 0 -or $nodeVersionOutput -notmatch '^v(\d+)\.(\d+)') {
        throw "无法读取 Node.js 版本。"
    }
    # $nodeMajor 与 $nodeMinor 是从 Node.js 版本字符串解析出的整数版本分量。
    # $Matches 是 PowerShell 正则匹配结果；$nodeMajor 与 $nodeMinor 保存主、次版本整数。
    $nodeMajor = [int]$Matches[1]
    $nodeMinor = [int]$Matches[2]
    if ($nodeMajor -lt 20 -or ($nodeMajor -eq 20 -and $nodeMinor -lt 19)) {
        throw "需要 Node.js 20.19 或更高版本。"
    }
}

function Assert-MediaMtxAuthConfiguration {
    # 确认 MediaMTX 配置启用了 RoomControl 的 HTTP 鉴权回调和必需的管理接口排除项。
    # $ConfigPath 是需要检查的 MediaMTX YAML 配置文件路径。
    param([Parameter(Mandatory = $true)][string]$ConfigPath)

    # $configuration 是配置文件全文；$requiredSettings 保存各条必需配置的正则表达式。
    $configuration = Get-Content -LiteralPath $ConfigPath -Raw
    $requiredSettings = @(
        '(?m)^authMethod:\s*http\s*$',
        '(?m)^authHTTPAddress:\s*https?://\S+/internal/mediamtx/auth\s*$',
        '(?m)^\s*-\s*action:\s*api\s*$',
        '(?m)^\s*-\s*action:\s*metrics\s*$',
        '(?m)^\s*-\s*action:\s*pprof\s*$'
    )
    # 若任意模式未在配置文本中匹配，说明该配置缺少必要的鉴权行为。
    if (@($requiredSettings | Where-Object { $configuration -notmatch $_ }).Count -gt 0) {
        throw "MediaMTX 配置缺少 RoomControl HTTP 鉴权回调或必需的 API 排除项：$ConfigPath。请执行 scripts\Get-MediaMtx.ps1 更新默认配置，或将 scripts\mediamtx.yml 中的鉴权设置合并到该配置后重试。"
    }
}
