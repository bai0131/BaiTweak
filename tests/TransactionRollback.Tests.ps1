#Requires -Version 5.1
# TransactionRollback.Tests.ps1 - 按不可变事务 ID 回滚（历史页批量回滚的基础）
#
# 关键不变量：
#   * 按事务 ID 回滚，不按模块猜“最近一次”
#   * 拒绝回滚：不存在的事务、非 Apply 事务、已回滚事务、模块与事务不匹配
#   * 多事务批量回滚逐条独立结算，互不影响
#
# 安全约束：全部使用临时状态目录与临时 HKCU 键，不触碰真实系统设置。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

$stateDir = Join-Path $env:TEMP ('BWT-TxRollback-' + [guid]::NewGuid().ToString('N'))
$keyA = 'HKCU:\Software\BaiWindowsToolsTxA'
$keyB = 'HKCU:\Software\BaiWindowsToolsTxB'
$keyC = 'HKCU:\Software\BaiWindowsToolsTxC'
$keyD = 'HKCU:\Software\BaiWindowsToolsTxD'
New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
Remove-Item $keyA, $keyB, $keyC, $keyD -Recurse -Force -ErrorAction SilentlyContinue
Initialize-Journal -StateDir $stateDir -EngineVersion '2.0.0' -CatalogVersion '1.0.0'

function New-TestModule([string]$id, [string]$path, [string]$name) {
    return [pscustomobject]@{
        id = $id; name = $id; category = 'REG'
        ops = @([pscustomobject]@{
                type = 'registry'; operationId = "$id.op01"
                path = $path; name = $name; kind = 'DWord'; data = 1
            })
    }
}

try {
    $moduleA = New-TestModule -id 'TX-A' -path $keyA -name 'ValueA'
    $moduleB = New-TestModule -id 'TX-B' -path $keyB -name 'ValueB'

    # ---- 建立两条独立的未回滚事务 ----
    $applyA = Invoke-ModuleApply -Module $moduleA -OpOverrides @()
    $applyB = Invoke-ModuleApply -Module $moduleB -OpOverrides @()
    Assert-True $applyA.Ok '事务 A 应用成功'
    Assert-True $applyB.Ok '事务 B 应用成功'

    $txA = Get-ModuleLastApply -ModuleId 'TX-A'
    $txB = Get-ModuleLastApply -ModuleId 'TX-B'
    Assert-True ($null -ne $txA.id -and $null -ne $txB.id) '两条事务都有不可变 ID'
    Assert-True ($txA.id -ne $txB.id) '两条事务 ID 不同'

    # ---- 拒绝路径：不存在 / 非 Apply / 不匹配 ----
    $missing = Invoke-TransactionRollback -Module $moduleA -SourceTransactionId ([guid]::NewGuid().ToString('D'))
    Assert-True (-not $missing.Ok) '不存在的事务被拒绝'
    Assert-True ($missing.Detail -match '不存在') '拒绝原因说明事务不存在'

    $mismatch = Invoke-TransactionRollback -Module $moduleA -SourceTransactionId $txB.id
    Assert-True (-not $mismatch.Ok) '模块与事务不匹配时被拒绝'
    Assert-True ($mismatch.Detail -match '不一致') '拒绝原因说明模块不一致'

    $rollbackTxId = (Get-Journal | Where-Object { $_.action -eq 'rollback' } | Select-Object -First 1)
    if ($rollbackTxId) {
        $notApply = Invoke-TransactionRollback -Module $moduleA -SourceTransactionId $rollbackTxId.id
        Assert-True (-not $notApply.Ok) '非 Apply 事务被拒绝'
    }

    # ---- 按事务 ID 精确回滚 B（不影响 A）----
    $rollbackB = Invoke-TransactionRollback -Module $moduleB -SourceTransactionId $txB.id
    Assert-True $rollbackB.Ok '按事务 ID 回滚成功'
    Assert-True ($rollbackB.SourceTransactionId -eq $txB.id) '回滚结果回报被回滚的源事务 ID'
    Assert-True ($null -eq (Get-ItemProperty -Path $keyB -Name ValueB -ErrorAction SilentlyContinue).ValueB) '事务 B 的变更已还原'
    Assert-True ((Get-ItemProperty -Path $keyA -Name ValueA -ErrorAction SilentlyContinue).ValueA -eq 1) '事务 A 的变更未被波及'

    # ---- 已回滚事务不可重复回滚 ----
    $again = Invoke-TransactionRollback -Module $moduleB -SourceTransactionId $txB.id
    Assert-True (-not $again.Ok) '已回滚的事务不能被再次回滚'
    Assert-True ($again.Detail -match '已经回滚|不允许') '拒绝原因说明状态不允许'

    # ---- 被中断的 Apply 仍可回滚（工作进程被杀的场景）----
    # 模拟方式：Apply 正常跑完后，直接把磁盘账本改回“运行中”形态——state=Applying、
    # hasChanges=false、completedAt=null，但已落盘的操作记录保持不变。这正是强杀工作进程
    # 留下的状态：引擎只在 Apply 收尾时才写 hasChanges 与最终状态。
    $moduleC = New-TestModule -id 'TX-C' -path $keyC -name 'ValueC'
    $applyC = Invoke-ModuleApply -Module $moduleC -OpOverrides @()
    Assert-True $applyC.Ok '事务 C 应用成功'

    $journalPath = Join-Path $stateDir 'journal.json'
    $doc = [IO.File]::ReadAllText($journalPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    foreach ($tx in $doc.transactions) {
        if ($tx.id -eq $applyC.TransactionId) {
            $tx.state = 'Applying'; $tx.hasChanges = $false; $tx.completedAt = $null
        }
    }
    [IO.File]::WriteAllText($journalPath, ($doc | ConvertTo-Json -Depth 64), (New-Object Text.UTF8Encoding($false)))

    $interrupted = Get-JournalTransactionById -TransactionId $applyC.TransactionId
    Assert-True ($interrupted.state -eq 'Applying' -and -not [bool]$interrupted.hasChanges) '磁盘账本已呈现中断形态'
    Assert-True (Test-JournalApplyActive -Transaction $interrupted) '中断的 Apply 仍被判定为“尚未还原”'
    Assert-True (@(Get-RecoveryTransactions | Where-Object id -eq $applyC.TransactionId).Count -eq 1) '中断事务出现在待恢复列表里'
    Assert-True ($null -ne (Get-ModuleLastApply -ModuleId 'TX-C')) '中断事务仍然挡住重复 Apply（保护原始快照）'

    $blockedReapply = Invoke-ModuleApply -Module $moduleC -OpOverrides @()
    Assert-True (-not $blockedReapply.Ok) '中断未回滚前拒绝重复 Apply'
    Assert-True ($blockedReapply.Results[0].detail -match '未回滚') '拒绝原因说明已有未回滚记录'

    $recoverC = Invoke-TransactionRollback -Module $moduleC -SourceTransactionId $applyC.TransactionId
    Assert-True $recoverC.Ok '被中断的 Apply 可以按事务 ID 回滚'
    Assert-True ($null -eq (Get-ItemProperty -Path $keyC -Name ValueC -ErrorAction SilentlyContinue).ValueC) '中断事务的变更已真正还原'
    Assert-True ((Get-JournalTransactionById -TransactionId $applyC.TransactionId).state -eq 'Reverted') '源事务被标记为已还原'
    Assert-True ($null -eq (Get-ModuleLastApply -ModuleId 'TX-C')) '回滚后不再有未还原记录'

    # ---- 反例：没有落盘操作的中断事务不该谎报“有变更可还原”----
    $pendingTx = Begin-JournalTransaction -ModuleId 'TX-D' -Action 'apply'
    Set-JournalTransactionState -TransactionId $pendingTx.id -State 'Applying'
    $emptyInterrupted = Get-JournalTransactionById -TransactionId $pendingTx.id
    Assert-True (-not (Test-JournalApplyActive -Transaction $emptyInterrupted)) '没有落盘操作的中断事务不算未还原'
    Assert-True (@(Get-RecoveryTransactions | Where-Object id -eq $pendingTx.id).Count -eq 0) '没有落盘操作的中断事务不进待恢复列表'

    # ---- 反例：真正不允许回滚的状态仍然被拒绝 ----
    $moduleD = New-TestModule -id 'TX-D' -path $keyD -name 'ValueD'
    $failedTx = Begin-JournalTransaction -ModuleId 'TX-D' -Action 'apply'
    Set-JournalTransactionState -TransactionId $failedTx.id -State 'Failed'
    $failedRollback = Invoke-TransactionRollback -Module $moduleD -SourceTransactionId $failedTx.id
    Assert-True (-not $failedRollback.Ok) 'Failed 事务仍被拒绝回滚'
    Assert-True ($failedRollback.Detail -match '不允许') '拒绝原因说明状态不允许'

    # ---- 批量：剩余未还原事务可逐个回滚 ----
    $pending = @(Get-Journal | Where-Object { Test-JournalApplyActive -Transaction $_ })
    Assert-True ($pending.Count -ge 1) '仍有未还原的 Apply 事务可供批量回滚'

    $bulkOk = 0
    foreach ($transaction in $pending) {
        $module = Get-ModuleById -Modules @($moduleA, $moduleB, $moduleC) -Id ([string]$transaction.moduleId)
        $result = Invoke-TransactionRollback -Module $module -SourceTransactionId ([string]$transaction.id)
        if ($result.Ok) { $bulkOk++ }
    }
    Assert-True ($bulkOk -eq $pending.Count) '批量回滚逐条成功'
    Assert-True (@(Get-Journal | Where-Object { Test-JournalApplyActive -Transaction $_ }).Count -eq 0) '批量回滚后没有未还原事务'
    Assert-True ($null -eq (Get-ItemProperty -Path $keyA -Name ValueA -ErrorAction SilentlyContinue).ValueA) '事务 A 也已还原'

    # ---- 幂等还原：当前值已与快照一致时不必再写一次 ----
    # 背景：有些值被系统保护，第三方进程根本写不进去（实测本机 Win11 的
    # Explorer\Advanced\TaskbarDa：New-ItemProperty / Set-ItemProperty / reg.exe / .NET SetValue
    # 全被拒绝，而同一个键里其他值都正常）。若还原时无条件硬写一遍，就会报失败并把模块永久卡在
    # RecoveryRequired。而“当前值已经等于原始值”恰恰说明没有东西需要还原。
    $idemKey = 'HKCU:\Software\BaiWindowsToolsTxIdem'
    Remove-Item $idemKey -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -Path $idemKey -Force | Out-Null
    New-ItemProperty -Path $idemKey -Name 'Same' -Value 3 -PropertyType DWord -Force | Out-Null

    $executorModule = Get-Module Executor
    $idemRecord = @{
        target = "$idemKey\Same"
        before = @{ keyExists = $true; exists = $true; kind = 'DWord'; data = 3 }
    }
    $idemUndo = & $executorModule { param($record) Undo-RegistryOp -OpRecord $record } $idemRecord
    Assert-True $idemUndo.ok '当前值已等于原始值时还原成功（不硬写一遍）'
    Assert-True ($idemUndo.detail -match '已与原始值一致') '还原说明指出值本来就一致、无需写入'
    Assert-True ((Get-ItemProperty -Path $idemKey -Name Same).Same -eq 3) '值仍然是原始值'

    # 反例：当前值与原始值不同时，必须真的写回去（幂等判断不能变成“不还原”）。
    New-ItemProperty -Path $idemKey -Name 'Same' -Value 9 -PropertyType DWord -Force | Out-Null
    $changedRecord = @{
        target = "$idemKey\Same"
        before = @{ keyExists = $true; exists = $true; kind = 'DWord'; data = 3 }
    }
    $changedUndo = & $executorModule { param($record) Undo-RegistryOp -OpRecord $record } $changedRecord
    Assert-True $changedUndo.ok '当前值不同时还原成功'
    Assert-True ($changedUndo.detail -match '恢复原值') '这种情形走的是真正写回的分支'
    Assert-True ((Get-ItemProperty -Path $idemKey -Name Same).Same -eq 3) '值确实被写回原始值'
    Remove-Item $idemKey -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host '[PASS] Transaction rollback tests completed.' -ForegroundColor Green
} finally {
    Remove-Item $keyA, $keyB, $keyC, $keyD -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue
}
