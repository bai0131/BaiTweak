#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking

$stateDir = Join-Path $env:TEMP ('BaiWindowsTools-Test-' + [guid]::NewGuid())
$regPath = 'HKCU:\Software\BaiWindowsToolsTest'
New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
Remove-Item $regPath -Recurse -Force -ErrorAction SilentlyContinue
Initialize-Journal -StateDir $stateDir

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

$module = [pscustomobject]@{
    id = 'TEST-01'; name = '测试'; category = 'REG'
    ops = @([pscustomobject]@{
        operationId = 'TEST-01.registry'; type = 'registry'; path = $regPath; name = 'TestValue'; kind = 'DWord'; data = 5
    })
}

try {
    # Round 1: original value absent
    $apply1 = Invoke-ModuleApply -Module $module -OpOverrides @()
    Assert-True $apply1.Ok '第 1 轮 Apply 成功'
    Assert-True ((Get-ItemProperty $regPath -Name TestValue).TestValue -eq 5) '第 1 轮目标值写入'
    $duplicate = Invoke-ModuleApply -Module $module -OpOverrides @()
    Assert-True (-not $duplicate.Ok) '未回滚前拒绝重复 Apply，保护原始快照'
    $rollback1 = Invoke-ModuleRollback -Module $module
    Assert-True $rollback1.Ok '第 1 轮 Rollback 成功'
    Assert-True ($null -eq (Get-ItemProperty $regPath -Name TestValue -ErrorAction SilentlyContinue).TestValue) '第 1 轮删除原本不存在的值'

    # Round 2: original value exists
    New-Item -Path $regPath -Force | Out-Null
    New-ItemProperty -Path $regPath -Name TestValue -Value 9 -PropertyType DWord -Force | Out-Null
    $apply2 = Invoke-ModuleApply -Module $module -OpOverrides @()
    Assert-True $apply2.Ok '第 2 轮 Apply 成功'
    Assert-True ((Get-ItemProperty $regPath -Name TestValue).TestValue -eq 5) '第 2 轮目标值写入'

    $pending = Get-ModuleLastApply -ModuleId $module.id
    Assert-True ($null -ne $pending) '第 2 轮未回滚 Apply 可被查询'
    Assert-True ($pending.ops[0].before.data -eq 9) '第 2 轮原值 9 已捕获'

    $rollback2 = Invoke-ModuleRollback -Module $module
    Assert-True $rollback2.Ok '第 2 轮 Rollback 成功'
    Assert-True ((Get-ItemProperty $regPath -Name TestValue).TestValue -eq 9) '第 2 轮恢复原值 9'
    Assert-True ((Get-JournalSummary).ActiveApps -eq 0) '无未回滚 Apply'

    # Reload journal from disk and validate again
    Initialize-Journal -StateDir $stateDir
    Assert-True ((Get-Journal).Count -eq 4) '磁盘账本重新加载后有 4 条事务记录'
    $diskDocument = Get-Content (Join-Path $stateDir 'journal.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($diskDocument.schemaVersion -eq 2) '磁盘账本使用 schemaVersion 2'
    Assert-True ($diskDocument.catalogVersion -eq '1.0.0') '磁盘账本记录 catalogVersion'
    Assert-True ($diskDocument.transactions[2].ops[0].operationId -eq 'TEST-01.registry') '操作记录持久化稳定 operationId'
    Assert-True ((Get-JournalSummary).ActiveApps -eq 0) '磁盘账本重新加载后状态正确'

    Write-Host '[PASS] Journal round-trip tests completed.' -ForegroundColor Green
} finally {
    Remove-Item $regPath -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue
}
