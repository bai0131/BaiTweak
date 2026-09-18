#Requires -Version 5.1
# ============================================================
#  BaiWindowsTools - Windows 系统优化工具箱 (数据与逻辑分离)
#  入口：管理员权限自检测 + 自动提权 (RunAs)
# ============================================================
[CmdletBinding()]
param(
    [switch]$NoElevate,
    [switch]$Validate,
    [string]$ReportPath,
    # 维护模式：清理账本里已还原（以及空操作/失败无改动）的记录。不碰系统，只动账本。
    [switch]$PruneReverted,
    # 连「状态非 Reverted 的回滚记录」也删。见 Remove-JournalRevertedTransactions 的说明。
    [switch]$IncludeProblemRecords
)

$ErrorActionPreference = 'Stop'

# 控制台编码与输出缓冲
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    [Console]::InputEncoding  = [System.Text.Encoding]::UTF8
} catch { }
$Host.UI.RawUI.WindowTitle = 'BaiWindowsTools 系统优化工具箱'

$script:ToolRoot = $PSScriptRoot
if (-not $script:ToolRoot) { $script:ToolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }

# ---- 加载核心模块（与界面无关的引擎层）----
Import-Module (Join-Path $script:ToolRoot 'lib\Admin.psm1') -DisableNameChecking
Import-Module (Join-Path $script:ToolRoot 'lib\Paths.psm1') -DisableNameChecking
Import-Module (Join-Path $script:ToolRoot 'lib\Journal.psm1') -DisableNameChecking
Import-Module (Join-Path $script:ToolRoot 'lib\Modules.psm1') -DisableNameChecking
Import-Module (Join-Path $script:ToolRoot 'lib\RestorePoint.psm1') -DisableNameChecking
Import-Module (Join-Path $script:ToolRoot 'lib\Executor.psm1') -DisableNameChecking
Import-Module (Join-Path $script:ToolRoot 'lib\Preflight.psm1') -DisableNameChecking

# 可变数据（账本、日志）不放在安装目录：安装目录通常对非管理员只读。
$script:ToolPaths = Resolve-ToolPaths -ToolRoot $script:ToolRoot -CreateStateDirectory

# ---- 管理员权限自检测 + 自动提权 ----
# Validate 与 PruneReverted 都不碰系统：前者只读查询，后者只改账本文件，
# 因此允许在非管理员终端运行（账本若在 ProgramData 下可能仍需要管理员，届时会明确报权限错误）。
if (-not $Validate -and -not $PruneReverted -and -not (Test-IsAdmin)) {
    if ($NoElevate) {
        Write-Host '[错误] 当前不是管理员权限，部分功能不可用。' -ForegroundColor Red
        exit 1
    }
    Write-Host '[提示] 需要管理员权限，正在请求提权 (UAC)...' -ForegroundColor Yellow
    $elevated = Invoke-SelfElevate -ToolRoot $script:ToolRoot
    if ($elevated) { exit 0 }
    Write-Host '[错误] 提权被取消或失败，无法继续。' -ForegroundColor Red
    exit 1
}

# ---- 初始化状态目录与数据 ----
$loadResult = Import-ToolModules -ConfigDir (Join-Path $script:ToolRoot 'config')
if (-not $loadResult.Ok) {
    Write-Host ("[错误] 模块数据加载失败: {0}" -f $loadResult.Error) -ForegroundColor Red
    if (-not $Validate) { Read-Host '按回车退出' }
    exit 1
}
# Journal compatibility is tied to the catalog actually loaded, not a duplicated constant.
Initialize-Journal -StateDir $script:ToolPaths.StateDir -EngineVersion '2.0.0' -CatalogVersion $loadResult.CatalogVersion

# ---- 账本维护模式：只清理已还原记录，不触碰系统 ----
if ($PruneReverted) {
    $summary = Get-JournalSummary
    Write-Host ''
    Write-Host '账本清理' -ForegroundColor Cyan
    Write-Host ("  账本: {0}" -f (Get-JournalPath))
    Write-Host ("  清理前: {0} 条事务，其中仍待还原 {1} 条" -f $summary.Total, $summary.ActiveApps)

    try {
        $result = Remove-JournalRevertedTransactions -IncludeProblemRecords:$IncludeProblemRecords
    } catch {
        Write-Host ("[错误] 清理失败: {0}" -f $_.Exception.Message) -ForegroundColor Red
        Write-Host '  账本未被修改。若账本位于 ProgramData 下，请以管理员身份重试。' -ForegroundColor DarkGray
        exit 1
    }

    if (-not $result.Rewritten) {
        Write-Host '  没有需要清理的记录，文件未改动。' -ForegroundColor Green
    } else {
        Write-Host ("  删除 {0} 条（已还原 {1}，无改动/空操作 {2}，回滚异常记录 {3}）" -f `
            $result.Removed, $result.RemovedReverted, $result.RemovedNoChange, $result.RemovedProblem)
        Write-Host ("  保留 {0} 条" -f $result.Kept)
        Write-Host ("  清理前的账本已备份为: {0}" -f $result.BackupPath) -ForegroundColor DarkGray
    }

    $after = Get-JournalSummary
    Write-Host ("  清理后: {0} 条事务，其中仍待还原 {1} 条" -f $after.Total, $after.ActiveApps)
    if ($after.ActiveApps -ne $summary.ActiveApps) {
        # 待还原的记录一条都不该被删掉；出现这种情况说明判定写错了，必须立刻暴露。
        Write-Host '[错误] 待还原记录数发生了变化——这不应该发生，请勿继续使用该账本并保留备份。' -ForegroundColor Red
        exit 2
    }
    exit 0
}

# ---- 只读预检模式 ----
if ($Validate) {
    if ([string]::IsNullOrWhiteSpace($ReportPath)) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $ReportPath = Join-Path $script:ToolPaths.LogsDir "preflight-$stamp.json"
    } elseif (-not [System.IO.Path]::IsPathRooted($ReportPath)) {
        # 相对路径按“内容根目录”解析；日志目录只作为默认输出位置。
        $ReportPath = Join-Path $script:ToolRoot $ReportPath
    }
    $report = Invoke-ToolPreflight -Modules $loadResult.Modules -Categories $loadResult.Categories -ReportPath $ReportPath
    Show-PreflightSummary -Report $report
    Write-Host ("  报告: {0}" -f $ReportPath) -ForegroundColor DarkGray
    if ($report.summary.blocked -gt 0) { exit 2 }
    exit 0
}

# ---- 启动 TUI ----
Import-Module (Join-Path $script:ToolRoot 'lib\Tui.psm1') -DisableNameChecking
Start-MainMenu -Modules $loadResult.Modules -Categories $loadResult.Categories -Profiles $loadResult.Profiles `
    -ToolRoot $script:ToolRoot -LogsDir $script:ToolPaths.LogsDir -StateDir $script:ToolPaths.StateDir
