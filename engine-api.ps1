#Requires -Version 5.1
<#
.SYNOPSIS
    BaiWindowsTools 只读引擎 API 入口。

.DESCRIPTION
    由管理员执行服务（BaiWindowsTools.EngineHost）以固定脚本路径调用，用于获取系统现状。
    仅执行只读查询，不会修改任何系统设置，也不会写入账本。

    结果输出：默认写入 -OutputPath 指定的文件（UTF-8、无 BOM）。
    之所以用文件而不是 stdout：中文适配器名等非 ASCII 内容经控制台管道传递时，
    会因父子进程代码页不一致而被破坏（实测会产出非法 JSON）。调用方只需按 UTF-8 读取文件。
    未提供 -OutputPath 时回退到 stdout，仅供人工排查使用。

    退出码：0 成功；3 失败（失败详情同样以 JSON 写入输出）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('GetStatus', 'ListDnsAdapters', 'ListAppxCandidates')]
    [string]$Action,

    [string]$OutputPath,

    [ValidateSet('portable', 'programdata', 'localappdata', 'env')]
    [string]$Mode
)

$ErrorActionPreference = 'Stop'

try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

function Write-ApiPayload {
    param([object]$Payload)
    $json = $Payload | ConvertTo-Json -Depth 8 -Compress
    if ($OutputPath) {
        $parent = Split-Path -Parent $OutputPath
        if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        [System.IO.File]::WriteAllText($OutputPath, $json, (New-Object System.Text.UTF8Encoding($false)))
        [Console]::Out.WriteLine('ok:' + $script:ApiAction)
    } else {
        [Console]::Out.Write($json)
    }
}

function Write-ErrorPayload {
    param([string]$Action, [string]$Message)
    # 错误也走同一格式与同一通道：调用方只需要处理一种输入。
    $payload = [ordered]@{ action = $Action; ok = $false; error = $Message }
    if ($OutputPath) {
        try {
            [System.IO.File]::WriteAllText($OutputPath, ($payload | ConvertTo-Json -Depth 4 -Compress), (New-Object System.Text.UTF8Encoding($false)))
        } catch { }
    } else {
        [Console]::Out.Write(($payload | ConvertTo-Json -Depth 4 -Compress))
    }
}

$script:ApiAction = $Action
trap {
    Write-ErrorPayload -Action $script:ApiAction -Message $_.Exception.Message
    exit 3
}

$toolRoot = $PSScriptRoot
if (-not $toolRoot) { $toolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }

Import-Module (Join-Path $toolRoot 'lib\Paths.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Admin.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Journal.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Modules.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\AppxPolicy.psm1') -DisableNameChecking
# EngineApi.Get-RestorePointState 依赖 RestorePoint 模块的判定逻辑（单一实现）。
Import-Module (Join-Path $toolRoot 'lib\RestorePoint.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\EngineApi.psm1') -DisableNameChecking

# 状态查询只需读取账本，但 Initialize-Journal 会创建状态目录；这里允许创建，
# 以便界面在首次运行时也能正确报告账本位置。
$paths = Resolve-ToolPaths -ToolRoot $toolRoot -CreateStateDirectory
if ($Mode -eq 'env') { $paths.Mode = 'env' }

$loadResult = Import-ToolModules -ConfigDir $paths.ConfigDir
if (-not $loadResult.Ok) { throw ('模块数据加载失败: ' + $loadResult.Error) }

Initialize-Journal -StateDir $paths.StateDir -EngineVersion '2.0.0' -CatalogVersion $loadResult.CatalogVersion

switch ($Action) {
    'GetStatus' {
        $payload = Get-EngineStatus -Modules $loadResult.Modules -EngineVersion '2.0.0' `
            -CatalogVersion $loadResult.CatalogVersion
    }
    'ListDnsAdapters' {
        $dnsModule = $loadResult.Modules | Where-Object { $_.id -eq 'NET-01' } | Select-Object -First 1
        $dnsOp = if ($dnsModule) { @($dnsModule.ops) | Where-Object { $_.type -eq 'dns' } | Select-Object -First 1 } else { $null }
        $payload = Get-EngineDnsAdapters -DnsOperation $dnsOp
    }
    'ListAppxCandidates' {
        $payload = Get-EngineAppxCandidates
    }
}

$payload.dataLocationMode = $paths.Mode
$payload.stateDirectory = $paths.StateDir
$payload.logsDirectory = $paths.LogsDir

Write-ApiPayload -Payload $payload
exit 0
