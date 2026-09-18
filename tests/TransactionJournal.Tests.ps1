#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

function Assert-Throws([scriptblock]$Action, [string]$Pattern, [string]$Message) {
    $threw = $false
    try { & $Action } catch {
        $threw = $true
        if ($Pattern -and $_.Exception.Message -notmatch $Pattern) {
            throw "ASSERT FAILED: $Message (unexpected error: $($_.Exception.Message))"
        }
    }
    Assert-True $threw $Message
}

function New-TestStateDir([string]$Name) {
    $path = Join-Path $env:TEMP ("BWT-JournalV2-$Name-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $path -Force | Out-Null
    return $path
}

$dirs = @()
try {
    # Atomic save and backup rotation.
    $atomicDir = New-TestStateDir 'atomic'; $dirs += $atomicDir
    Initialize-Journal -StateDir $atomicDir
    $tx1 = Begin-JournalTransaction -ModuleId 'ATOMIC-1' -Action apply
    Set-JournalTransactionState -TransactionId $tx1.id -State Failed -HasChanges $false
    $firstBytes = [IO.File]::ReadAllText((Join-Path $atomicDir 'journal.json'), [Text.Encoding]::UTF8)
    $tx2 = Begin-JournalTransaction -ModuleId 'ATOMIC-2' -Action apply
    Assert-True (Test-Path (Join-Path $atomicDir 'journal.json.bak')) '原子替换保留 journal.json.bak'
    $backupBytes = [IO.File]::ReadAllText((Join-Path $atomicDir 'journal.json.bak'), [Text.Encoding]::UTF8)
    Assert-True ($backupBytes -eq $firstBytes) '备份保存紧邻写入前的完整主文件'
    Assert-True (-not (Test-Path (Join-Path $atomicDir 'journal.json.tmp'))) '原子写入后不遗留临时文件'
    Set-JournalTransactionState -TransactionId $tx2.id -State Failed -HasChanges $false

    # Corrupt main fails closed, is preserved, and backup recovery is explicit.
    $corruptDir = New-TestStateDir 'corrupt'; $dirs += $corruptDir
    Initialize-Journal -StateDir $corruptDir
    $good = Begin-JournalTransaction -ModuleId 'GOOD' -Action apply
    Set-JournalTransactionState -TransactionId $good.id -State Failed -HasChanges $false
    $backupPath = Join-Path $corruptDir 'journal.json.bak'
    Assert-True (Test-Path $backupPath) '有效备份已建立'
    $corruptText = '{ broken json'
    [IO.File]::WriteAllText((Join-Path $corruptDir 'journal.json'), $corruptText, (New-Object Text.UTF8Encoding($false)))
    Assert-Throws { Get-Journal | Out-Null } 'invalid JSON|corrupt' '损坏主账本读取失败并关闭执行'
    Assert-True ([IO.File]::ReadAllText((Join-Path $corruptDir 'journal.json')) -eq $corruptText) '损坏主账本原样保留'
    $restored = Restore-JournalBackup
    Assert-True ($restored.schemaVersion -eq 2) '显式备份恢复返回有效 v2 文档'
    Assert-True (@(Get-Journal).Count -ge 1) '显式恢复后账本可读取'

    # Incompatible schema also fails closed.
    $badSchema = '{"schemaVersion":99,"engineVersion":"x","catalogVersion":"1.0.0","updatedAt":"2026-01-01T00:00:00Z","transactions":[]}'
    [IO.File]::WriteAllText((Join-Path $corruptDir 'journal.json'), $badSchema, (New-Object Text.UTF8Encoding($false)))
    Assert-Throws { Initialize-Journal -StateDir $corruptDir } 'unsupported|incompatible' '不兼容 schema 拒绝初始化且不清空'
    Assert-True ([IO.File]::ReadAllText((Join-Path $corruptDir 'journal.json')) -eq $badSchema) '不兼容账本原样保留'

    # Deterministic legacy migration and original backup.
    $legacyDir = New-TestStateDir 'legacy'; $dirs += $legacyDir
    $legacyEntry = [ordered]@{ ts='2025-01-02 03:04:05'; module='LEGACY'; action='apply'; ok=$true; reverted=$false; ops=@(
        [ordered]@{ ok=$true; type='registry'; target='HKCU:\Legacy\Value'; before=@{exists=$false}; after='1'; detail='' }
    ) }
    $legacy = '[' + ($legacyEntry | ConvertTo-Json -Depth 10) + ']'
    [IO.File]::WriteAllText((Join-Path $legacyDir 'journal.json'), $legacy, (New-Object Text.UTF8Encoding($false)))
    Initialize-Journal -StateDir $legacyDir
    $migrated = Get-Content (Join-Path $legacyDir 'journal.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($migrated.schemaVersion -eq 2) '旧数组自动迁移为 v2 顶层对象'
    Assert-True ($migrated.transactions[0].moduleId -eq 'LEGACY') '旧 module 字段迁移为 moduleId'
    Assert-True ($migrated.transactions[0].ops[0].operationId -match '^legacy:') '旧操作获得确定性 operationId'
    Assert-True ([IO.File]::ReadAllText((Join-Path $legacyDir 'journal.json.bak'), [Text.Encoding]::UTF8) -eq $legacy) '迁移保留原始旧账本备份'
    $migrationId = [string]$migrated.transactions[0].ops[0].operationId
    Copy-Item (Join-Path $legacyDir 'journal.json.bak') (Join-Path $legacyDir 'journal.json') -Force
    Initialize-Journal -StateDir $legacyDir
    $migratedAgain = Get-Content (Join-Path $legacyDir 'journal.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($migratedAgain.transactions[0].ops[0].operationId -eq $migrationId) '重复迁移生成相同 operationId'

    # Rollback maps command definitions by operationId, not current array position.
    $mappingDir = New-TestStateDir 'mapping'; $dirs += $mappingDir
    Initialize-Journal -StateDir $mappingDir
    $marker1 = Join-Path $mappingDir 'one.txt'
    $marker2 = Join-Path $mappingDir 'two.txt'
    $applyModule = [pscustomobject]@{ id='MAP'; readOnly=$false; ops=@(
        [pscustomobject]@{ operationId='MAP.ONE'; type='command'; shell='powershell'; apply="[IO.File]::WriteAllText('$marker1','applied')"; rollback="[IO.File]::Delete('$marker1')" },
        [pscustomobject]@{ operationId='MAP.TWO'; type='command'; shell='powershell'; apply="[IO.File]::WriteAllText('$marker2','applied')"; rollback="[IO.File]::Delete('$marker2')" }
    ) }
    $mappedApply = Invoke-ModuleApply -Module $applyModule -OpOverrides @()
    Assert-True $mappedApply.Ok '命令映射测试 Apply 成功'
    $reordered = [pscustomobject]@{ id='MAP'; readOnly=$false; ops=@($applyModule.ops[1], $applyModule.ops[0]) }
    $mappedRollback = Invoke-ModuleRollback -Module $reordered
    Assert-True $mappedRollback.Ok '目录重排后按 operationId/已存快照回滚成功'
    Assert-True (-not (Test-Path $marker1) -and -not (Test-Path $marker2)) '重排未导致错误位置命令被调用'

    # Partial apply and partial rollback both remain recoverable.
    $partialDir = New-TestStateDir 'partial'; $dirs += $partialDir
    Initialize-Journal -StateDir $partialDir
    $partialMarker = Join-Path $partialDir 'changed.txt'
    $partialModule = [pscustomobject]@{ id='PARTIAL'; readOnly=$false; ops=@(
        [pscustomobject]@{ operationId='PARTIAL.CHANGE'; type='command'; shell='powershell'; apply="[IO.File]::WriteAllText('$partialMarker','changed')"; rollback="[IO.File]::Delete('$partialMarker')" },
        [pscustomobject]@{ operationId='PARTIAL.FAIL'; type='command'; shell='cmd'; apply='exit 7'; rollback='exit 9' }
    ) }
    $partialApply = Invoke-ModuleApply -Module $partialModule -OpOverrides @()
    Assert-True (-not $partialApply.Ok -and $partialApply.State -eq 'RecoveryRequired') '部分 Apply 标记 RecoveryRequired'
    $active = Get-ModuleLastApply -ModuleId 'PARTIAL'
    Assert-True ($active.ops.Count -eq 2 -and $active.ops[0].status -eq 'Applied' -and $active.ops[1].status -eq 'Failed') '每个 Apply 操作结果均已单独持久化'
    $timestamped = @($active.ops | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_.startedAt) -and -not [string]::IsNullOrWhiteSpace([string]$_.completedAt) })
    Assert-True ($timestamped.Count -eq 2) '每个已提交操作均带有开始/完成时间戳'
    $diskMidApply = Get-Content (Join-Path $partialDir 'journal.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $diskTx = @($diskMidApply.transactions | Where-Object { $_.id -eq $active.id })[0]
    Assert-True ($diskTx.state -in @('Applied','RecoveryRequired','Failed')) 'Apply 结束后磁盘账本已含最终事务状态'
    Assert-True (@(Get-RecoveryTransactions | Where-Object id -eq $active.id).Count -eq 1) '恢复查询返回部分 Apply 事务'
    $partialRollback = Invoke-ModuleRollback -Module $partialModule
    Assert-True (-not $partialRollback.Ok -and $partialRollback.State -eq 'RecoveryRequired') '部分 Rollback 保持 RecoveryRequired'
    Assert-True (-not (Test-Path $partialMarker)) '可回滚操作仍被成功撤销'
    $afterPartial = @(Get-Journal)
    $source = @($afterPartial | Where-Object id -eq $active.id)[0]
    $rollbackTx = @($afterPartial | Where-Object id -eq $partialRollback.TransactionId)[0]
    Assert-True ($source.state -eq 'RecoveryRequired' -and $rollbackTx.state -eq 'RecoveryRequired') '原 Apply 与 Rollback 事务均记录恢复状态'

    # Named mutex timeout semantics are exercised with another PowerShell process.
    $mutexDir = New-TestStateDir 'mutex'; $dirs += $mutexDir
    Initialize-Journal -StateDir $mutexDir -MutexTimeoutSeconds 1
    $journalPath = Join-Path $mutexDir 'journal.json'
    $fullPath = [IO.Path]::GetFullPath($journalPath).ToUpperInvariant()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($fullPath)) } finally { $sha.Dispose() }
    $hex = -join @($hash | Select-Object -First 12 | ForEach-Object { $_.ToString('x2') })
    $mutexName = 'Local\BaiWindowsTools.Journal.' + $hex
    $readyFile = Join-Path $mutexDir 'ready'
    $holderScript = Join-Path $mutexDir 'hold.ps1'
    $holderContent = @"
`$created = `$false
`$mutex = New-Object Threading.Mutex(`$false, '$mutexName', [ref]`$created)
`$null = `$mutex.WaitOne()
[IO.File]::WriteAllText('$readyFile', 'ready')
Start-Sleep -Seconds 4
`$mutex.ReleaseMutex()
`$mutex.Dispose()
"@
    [IO.File]::WriteAllText($holderScript, $holderContent, (New-Object Text.UTF8Encoding($false)))
    $holder = Start-Process powershell.exe -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',$holderScript) -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(5)
    while (-not (Test-Path $readyFile) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
    Assert-True (Test-Path $readyFile) '并发测试进程已持有命名互斥锁'
    Assert-Throws { Get-Journal | Out-Null } 'Timed out.*journal mutex' '互斥锁超时清晰失败而非并发写入'
    $holder.WaitForExit()
    Assert-True (@(Get-Journal).Count -eq 0) '互斥锁释放后账本恢复可访问'
    $firstRead = @(Get-Journal)
    $secondRead = @(Get-Journal)
    Assert-True ($firstRead.Count -eq 0 -and $secondRead.Count -eq 0) '命名互斥锁支持连续两次顺序获取'

    # ---------- 账本清理：只删不构成「待还原变更」的记录 ----------
    # 硬约束（也是这个功能唯一危险的地方）：Test-JournalApplyActive 为真的记录一条都不能删，
    # 那是唯一的回滚依据。下面的断言就是围绕这条来的。
    $pruneDir = New-TestStateDir 'Prune'
    $dirs += $pruneDir
    Initialize-Journal -StateDir $pruneDir

    # 已还原（可删）
    $revertedIds = @()
    foreach ($i in 1..2) {
        $tx = Begin-JournalTransaction -ModuleId "P-REV-$i" -Action apply
        Commit-JournalOperation -TransactionId $tx.id -OperationId 'P.op01' -Provider 'registry' `
            -Target 'HKCU:\Software\BwtPruneTest\X' -Status 'Applied'
        Set-JournalTransactionState -TransactionId $tx.id -State 'Applied' -HasChanges $true
        Set-JournalTransactionState -TransactionId $tx.id -State 'Reverted' -HasChanges $true
        $revertedIds += $tx.id
    }

    # 待还原（必须保留）
    $pending = Begin-JournalTransaction -ModuleId 'P-PENDING' -Action apply
    Commit-JournalOperation -TransactionId $pending.id -OperationId 'P.op01' -Provider 'registry' `
        -Target 'HKCU:\Software\BwtPruneTest\X' -Status 'Applied'
    Set-JournalTransactionState -TransactionId $pending.id -State 'Applied' -HasChanges $true

    # 被中断的 Apply（必须保留：已落盘的操作代表真实修改）
    $interrupted = Begin-JournalTransaction -ModuleId 'P-INTERRUPTED' -Action apply
    Set-JournalTransactionState -TransactionId $interrupted.id -State 'Applying'
    Commit-JournalOperation -TransactionId $interrupted.id -OperationId 'P.op01' -Provider 'registry' `
        -Target 'HKCU:\Software\BwtPruneTest\X' -Status 'Applied'

    # 空操作 Apply（可删：没有任何改动）
    $noOp = Begin-JournalTransaction -ModuleId 'P-NOOP' -Action apply
    Commit-JournalOperation -TransactionId $noOp.id -OperationId 'P.op01' -Provider 'registry' `
        -Target 'HKCU:\Software\BwtPruneTest\X' -Status 'Skipped' -Skipped:$true
    Set-JournalTransactionState -TransactionId $noOp.id -State 'Applied' -HasChanges $false

    # 某次回滚出过问题的记录（默认保留）
    $problem = Begin-JournalTransaction -ModuleId 'P-PROBLEM' -Action rollback
    Set-JournalTransactionState -TransactionId $problem.id -State 'RecoveryRequired' -HasChanges $true

    Assert-True (@(Get-Journal).Count -eq 6) '清理前账本共 6 条事务'
    Assert-True ((Get-JournalSummary).ActiveApps -eq 2) '清理前有 2 条待还原（已应用 + 被中断）'

    $pruned = Remove-JournalRevertedTransactions
    Assert-True ($pruned.Rewritten) '存在可清理记录时确实重写了账本'
    Assert-True ($pruned.Removed -eq 3) '默认清理删除 3 条（2 条已还原 + 1 条空操作）'
    Assert-True ($pruned.RemovedReverted -eq 2 -and $pruned.RemovedNoChange -eq 1 -and $pruned.RemovedProblem -eq 0) '删除分类计数正确'
    Assert-True ($pruned.Kept -eq 3) '保留 3 条'
    Assert-True (Test-Path $pruned.BackupPath) '清理前的内容已备份为 journal.json.bak'

    Assert-True ($null -eq (Get-JournalTransactionById -TransactionId $revertedIds[0])) '已还原的记录被删除'
    Assert-True ($null -eq (Get-JournalTransactionById -TransactionId $noOp.id)) '空操作 Apply 记录被删除'
    Assert-True ($null -ne (Get-JournalTransactionById -TransactionId $pending.id)) '待还原的 Apply 记录被保留'
    Assert-True ($null -ne (Get-JournalTransactionById -TransactionId $interrupted.id)) '被中断的 Apply 记录被保留'
    Assert-True ($null -ne (Get-JournalTransactionById -TransactionId $problem.id)) '回滚异常记录默认保留'
    Assert-True ((Get-JournalSummary).ActiveApps -eq 2) '清理不影响待还原计数（回滚能力未被削弱）'
    Assert-True (@(Get-Journal).Count -eq 3) '清理后账本仍可正常读取'

    $prunedAgain = Remove-JournalRevertedTransactions -IncludeProblemRecords
    Assert-True ($prunedAgain.Removed -eq 1 -and $prunedAgain.RemovedProblem -eq 1) '只有指定 -IncludeProblemRecords 才删回滚异常记录'
    Assert-True ($null -eq (Get-JournalTransactionById -TransactionId $problem.id)) '回滚异常记录被删除'
    Assert-True ((Get-JournalSummary).ActiveApps -eq 2) '删除异常记录同样不影响待还原计数'

    $nothing = Remove-JournalRevertedTransactions
    Assert-True ($nothing.Removed -eq 0 -and -not $nothing.Rewritten) '无记录可清理时不重写文件（避免无谓覆盖备份）'

    Write-Host '[PASS] Transaction journal v2 tests completed.' -ForegroundColor Green
} finally {
    foreach ($dir in $dirs) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
}
