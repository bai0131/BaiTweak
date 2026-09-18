# Paths.psm1 - 运行期数据位置解析（与 C# 端 ContentRootLocator 保持一致的优先级）
#
# 为什么需要它：安装目录（通常是 Program Files）对非管理员只读，而回滚账本需要被
# 执行服务写入、被界面读取。因此可变数据必须放在安装目录之外。
#
# 优先级：
#   1. 环境变量 BAIWINDOWSTOOLS_STATE_DIR / BAIWINDOWSTOOLS_LOGS_DIR（测试与 CI 使用）
#   2. 便携模式：安装根目录存在 portable.marker 文件 → <根>\state、<根>\logs
#   3. 机器级：%ProgramData%\BaiWindowsTools\{State,Logs}
#   4. 回退：%LOCALAPPDATA%\BaiWindowsTools\{State,Logs}（ProgramData 不可用时）

function Test-DirectoryWritable {
    param([Parameter(Mandatory)][string]$Path)
    try {
        if (-not (Test-Path $Path)) { New-Item -ItemType Directory -Path $Path -Force -ErrorAction Stop | Out-Null }
        $probe = Join-Path $Path ('.write-probe-' + [guid]::NewGuid().ToString('N'))
        [System.IO.File]::WriteAllText($probe, 'probe')
        Remove-Item $probe -Force -ErrorAction SilentlyContinue
        return $true
    } catch {
        return $false
    }
}

function Resolve-ToolPaths {
    <#
    .SYNOPSIS
        解析内容根目录与可变数据目录。
    .OUTPUTS
        含 Root / ConfigDir / StateDir / LogsDir / Mode 的哈希表。
        Mode 取值：env / portable / programdata / localappdata / root-fallback
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ToolRoot,
        [switch]$CreateStateDirectory
    )

    $stateOverride = $env:BAIWINDOWSTOOLS_STATE_DIR
    $logsOverride  = $env:BAIWINDOWSTOOLS_LOGS_DIR
    if (-not [string]::IsNullOrWhiteSpace($stateOverride) -or -not [string]::IsNullOrWhiteSpace($logsOverride)) {
        $stateDir = if ($stateOverride) { $stateOverride } else { Join-Path $ToolRoot 'state' }
        $logsDir  = if ($logsOverride)  { $logsOverride }  else { Join-Path $ToolRoot 'logs' }
        return @{
            Root = $ToolRoot; ConfigDir = (Join-Path $ToolRoot 'config')
            StateDir = $stateDir; LogsDir = $logsDir; Mode = 'env'
        }
    }

    $portableMarker = Join-Path $ToolRoot 'portable.marker'
    if (Test-Path $portableMarker) {
        return @{
            Root = $ToolRoot; ConfigDir = (Join-Path $ToolRoot 'config')
            StateDir = (Join-Path $ToolRoot 'state'); LogsDir = (Join-Path $ToolRoot 'logs'); Mode = 'portable'
        }
    }

    $programDataBase = if ($env:ProgramData) { $env:ProgramData } else { $null }
    if ($programDataBase) {
        $stateDir = Join-Path $programDataBase 'BaiWindowsTools\State'
        $logsDir  = Join-Path $programDataBase 'BaiWindowsTools\Logs'
        if (-not $CreateStateDirectory -or (Test-DirectoryWritable -Path $stateDir)) {
            return @{
                Root = $ToolRoot; ConfigDir = (Join-Path $ToolRoot 'config')
                StateDir = $stateDir; LogsDir = $logsDir; Mode = 'programdata'
            }
        }
    }

    $localBase = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { $ToolRoot }
    return @{
        Root = $ToolRoot; ConfigDir = (Join-Path $ToolRoot 'config')
        StateDir = (Join-Path $localBase 'BaiWindowsTools\State')
        LogsDir  = (Join-Path $localBase 'BaiWindowsTools\Logs')
        Mode = 'localappdata'
    }
}

Export-ModuleMember -Function Resolve-ToolPaths, Test-DirectoryWritable
