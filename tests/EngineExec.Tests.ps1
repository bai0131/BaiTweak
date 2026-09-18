#Requires -Version 5.1
# EngineExec.Tests.ps1 - 写操作执行入口测试
#
# 安全约束：测试通过 BAIWINDOWSTOOLS_STATE_DIR 把账本指向临时目录，并且只使用
# REG-13（菜单显示延迟）这一低风险、单键、可精确回滚的模块做真实读写。
# 所有拒绝路径都在“不修改系统”的前提下验证。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$execScript = Join-Path $root 'engine-exec.ps1'

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

function Invoke-EngineExec {
    param(
        [Parameter(Mandatory)][string]$Action,
        [string[]]$ModuleIds,
        [string[]]$JournalEntryIds,
        [string[]]$ConfirmedRiskIds,
        [string]$RestorePointPolicy = 'Skip',
        [string]$TargetUserSid,
        [Parameter(Mandatory)][string]$WorkDir
    )
    $eventPath = Join-Path $WorkDir ("events-{0}.jsonl" -f [guid]::NewGuid().ToString('N'))
    $resultPath = Join-Path $WorkDir ("result-{0}.json" -f [guid]::NewGuid().ToString('N'))
    $arguments = @(
        '-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
        '-File', $execScript, '-Action', $Action,
        '-RestorePointPolicy', $RestorePointPolicy,
        '-EventPath', $eventPath, '-ResultPath', $resultPath
    )
    # 数组参数拼成一个 token（逗号分隔）——必须与执行服务的做法一致（EngineSession 里也是 Join(',')）。
    # 一个 id 一个参数是不行的：`powershell -File` 的 `[string[]]` 只绑定紧跟的第一个值，
    # 剩下的会被当成位置参数落到下一个参数上（曾把第二个模块 id 绑成了事务 ID）。
    if ($ModuleIds) { $arguments += '-ModuleIds'; $arguments += ($ModuleIds -join ',') }
    if ($JournalEntryIds) { $arguments += '-JournalEntryIds'; $arguments += ($JournalEntryIds -join ',') }
    if ($ConfirmedRiskIds) { $arguments += '-ConfirmedRiskIds'; $arguments += ($ConfirmedRiskIds -join ',') }
    if ($TargetUserSid) { $arguments += '-TargetUserSid'; $arguments += $TargetUserSid }

    $process = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -PassThru -Wait -WindowStyle Hidden
    $result = if (Test-Path $resultPath) {
        [System.IO.File]::ReadAllText($resultPath, [System.Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
    } else { $null }
    $events = if (Test-Path $eventPath) {
        @([System.IO.File]::ReadAllLines($eventPath, [System.Text.UTF8Encoding]::new($false)) |
            Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
    } else { @() }

    return @{ ExitCode = $process.ExitCode; Result = $result; Events = $events }
}

$workDir = Join-Path $env:TEMP ('BWT-Exec-' + [guid]::NewGuid().ToString('N'))
$stateDir = Join-Path $workDir 'state'
New-Item -ItemType Directory -Path $stateDir -Force | Out-Null

$menuPath = 'HKCU:\Control Panel\Desktop'
$menuOriginal = (Get-ItemProperty -Path $menuPath -Name MenuShowDelay -ErrorAction SilentlyContinue).MenuShowDelay

# 子进程继承环境变量，因此账本与日志都被引导到临时目录，不会污染真实数据。
$env:BAIWINDOWSTOOLS_STATE_DIR = $stateDir
$env:BAIWINDOWSTOOLS_LOGS_DIR = Join-Path $workDir 'logs'

try {
    # ---- 拒绝路径（必须先于任何系统修改）----
    $unknown = Invoke-EngineExec -Action Apply -ModuleIds 'NO-SUCH-MODULE' -WorkDir $workDir
    Assert-True ($unknown.ExitCode -ne 0) '未知模块被拒绝'
    Assert-True ($unknown.Result.errorCode -eq 'UnknownModule') '未知模块返回明确错误码'

    # 目录里原本的 NET-02 / MNT-03（因不可逆而锁定）已于第 18 轮删除，现在可能没有 locked 模块。
    # ModuleLocked 这条拒绝路径由 EngineHost.Tests 的合成目录用例端到端覆盖
    # （SyntheticCatalogRoot 注入 SYN-LOCKED-01 后跑真实 engine-api.ps1）；这里只在目录里
    # 确实存在 locked 模块时才验证，没有就如实打印跳过，不假装通过。
    $catalog = Get-Content (Join-Path $root 'config\modules.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $lockedId = @($catalog.modules | Where-Object { $_.locked } | Select-Object -First 1).id
    if ($lockedId) {
        $locked = Invoke-EngineExec -Action Apply -ModuleIds $lockedId -WorkDir $workDir
        Assert-True ($locked.ExitCode -ne 0) '锁定模块被拒绝'
        Assert-True ($locked.Result.errorCode -eq 'ModuleLocked') '锁定模块返回明确错误码'
    } else {
        Write-Host '[SKIP] 目录里没有 locked 模块（第 18 轮已删除 NET-02/MNT-03）——该路径由 EngineHost.Tests 的合成目录用例覆盖' -ForegroundColor Yellow
    }

    $needsConfirm = Invoke-EngineExec -Action Apply -ModuleIds 'REG-12' -WorkDir $workDir
    Assert-True ($needsConfirm.ExitCode -ne 0) '高风险模块未确认时被拒绝'
    Assert-True ($needsConfirm.Result.errorCode -eq 'ConfirmationRequired') '未确认返回 ConfirmationRequired'

    $interactive = Invoke-EngineExec -Action Apply -ModuleIds 'NET-01' -WorkDir $workDir
    Assert-True ($interactive.ExitCode -ne 0) '交互式模块在缺少选项时被拒绝'
    Assert-True ($interactive.Result.errorCode -eq 'InteractiveOptionsRequired') '交互式模块返回明确错误码'

    $foreignSid = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13' -TargetUserSid 'S-1-5-21-0000000000-0000000000-0000000000-9999' -WorkDir $workDir
    Assert-True ($foreignSid.ExitCode -ne 0) '目标用户 SID 不一致时被拒绝'
    Assert-True ($foreignSid.Result.errorCode -eq 'TargetUserMismatch') 'SID 不一致返回 TargetUserMismatch'
    Assert-True ((Get-ItemProperty -Path $menuPath -Name MenuShowDelay -ErrorAction SilentlyContinue).MenuShowDelay -eq $menuOriginal) `
        '拒绝路径没有修改系统'

    $noModules = Invoke-EngineExec -Action Apply -ModuleIds @() -WorkDir $workDir
    Assert-True ($noModules.ExitCode -ne 0) '未指定模块时被拒绝'

    # ---- 真实 Apply → Rollback 闭环（低风险单键模块）----
    $apply = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($apply.ExitCode -eq 0) 'REG-13 应用成功'
    Assert-True ($apply.Result.ok) '应用结果标记为成功'
    Assert-True ($apply.Result.modules[0].moduleId -eq 'REG-13') '结果包含模块 ID'
    Assert-True (-not [string]::IsNullOrWhiteSpace([string]$apply.Result.modules[0].transactionId)) '结果包含账本事务 ID'
    Assert-True ((Get-ItemProperty -Path $menuPath -Name MenuShowDelay).MenuShowDelay -eq '0') '菜单延迟已写入 0'

    $eventTypes = @($apply.Events | ForEach-Object { $_.eventType })
    Assert-True ($eventTypes -contains 'RequestAccepted') '事件流包含 RequestAccepted'
    Assert-True ($eventTypes -contains 'ModuleStarted') '事件流包含 ModuleStarted'
    Assert-True ($eventTypes -contains 'OperationCompleted') '事件流包含 OperationCompleted'
    Assert-True ($eventTypes -contains 'JournalCommitted') '事件流包含 JournalCommitted'
    Assert-True ($eventTypes -contains 'RequestCompleted') '事件流包含 RequestCompleted'

    $journalFile = Join-Path $stateDir 'journal.json'
    Assert-True (Test-Path $journalFile) '账本已写入临时状态目录'
    $journal = Get-Content $journalFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($journal.schemaVersion -eq 2) '账本为 schemaVersion 2'
    Assert-True (@($journal.transactions).Count -ge 1) '账本包含事务记录'
    Assert-True ($journal.transactions[-1].state -eq 'Applied') '事务状态为 Applied'
    Assert-True ($journal.transactions[-1].ops[0].operationId -eq 'REG-13.op01') '事务记录包含稳定 operationId'

    $duplicate = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($duplicate.ExitCode -ne 0) '未回滚前拒绝重复应用'

    $rollback = Invoke-EngineExec -Action Rollback -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($rollback.ExitCode -eq 0) 'REG-13 回滚成功'
    $restored = (Get-ItemProperty -Path $menuPath -Name MenuShowDelay -ErrorAction SilentlyContinue).MenuShowDelay
    Assert-True ($restored -eq $menuOriginal) ('回滚恢复原始值: {0}' -f $restored)

    $journalAfter = Get-Content $journalFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True (@($journalAfter.transactions | Where-Object { $_.state -eq 'Reverted' }).Count -ge 1) '回滚后出现 Reverted 事务'

    # ---- 多模块批量 Apply → Rollback（预设「一键应用」走的就是这条路径）----
    # 界面上的「应用此预设」把一批模块一次提交给执行入口，因此这里必须证明批次真的逐个执行、
    # 也能逐个回滚，而不是只跑了第一个。
    $mousePath = 'HKCU:\Control Panel\Mouse'
    $mouseNames = @('MouseSpeed', 'MouseThreshold1', 'MouseThreshold2')
    $mouseOriginal = @{}
    foreach ($valueName in $mouseNames) {
        $mouseOriginal[$valueName] = (Get-ItemProperty -Path $mousePath -Name $valueName -ErrorAction SilentlyContinue).$valueName
    }

    $batchApply = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13', 'GAM-03' -WorkDir $workDir
    Assert-True ($batchApply.ExitCode -eq 0) '批量应用两个模块成功'
    $batchModules = @($batchApply.Result.modules)
    Assert-True ($batchModules.Count -eq 2) '批量结果逐个列出两个模块'
    Assert-True ($batchModules[0].moduleId -eq 'REG-13' -and $batchModules[1].moduleId -eq 'GAM-03') '批量结果保持传入的模块顺序'
    Assert-True (@($batchModules | Where-Object { $_.status -ne 'Succeeded' }).Count -eq 0) '批量结果里没有失败模块（模块级字段是 status，不是 ok）'
    Assert-True ((Get-ItemProperty -Path $menuPath -Name MenuShowDelay).MenuShowDelay -eq '0') '批次里的第一个模块已生效'
    Assert-True ((Get-ItemProperty -Path $mousePath -Name MouseSpeed).MouseSpeed -eq '0') '批次里的第二个模块已生效'
    $batchStarted = @($batchApply.Events | Where-Object { $_.eventType -eq 'ModuleStarted' } | ForEach-Object { $_.moduleId })
    Assert-True ($batchStarted -contains 'REG-13' -and $batchStarted -contains 'GAM-03') '事件流里两个模块都开始了'

    $batchRollback = Invoke-EngineExec -Action Rollback -ModuleIds 'REG-13', 'GAM-03' -WorkDir $workDir
    Assert-True ($batchRollback.ExitCode -eq 0) '批量回滚成功'
    Assert-True ((Get-ItemProperty -Path $menuPath -Name MenuShowDelay).MenuShowDelay -eq $menuOriginal) '批量回滚恢复第一个模块的原值'
    foreach ($valueName in $mouseNames) {
        Assert-True ((Get-ItemProperty -Path $mousePath -Name $valueName).$valueName -eq $mouseOriginal[$valueName]) `
            ("批量回滚恢复第二个模块的原值: {0}" -f $valueName)
    }

    # ---- 按多个事务 ID 一次回滚（历史页批量回滚走的就是这条路径）----
    # 与 -ModuleIds 同理：事务 ID 列表必须拼成一个参数，否则第二个 ID 会被绑到别的参数上，
    # 结果只回滚了第一条——而账本看起来"回滚过了"。
    $byIdsApply = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13,GAM-03' -WorkDir $workDir
    Assert-True ($byIdsApply.ExitCode -eq 0) '为按事务回滚准备两条 Apply'
    $txIds = @($byIdsApply.Result.modules | ForEach-Object { [string]$_.transactionId })
    Assert-True ($txIds.Count -eq 2 -and ($txIds | Where-Object { $_ }).Count -eq 2) '两次 Apply 各自拿到事务 ID'

    $byIdsRollback = Invoke-EngineExec -Action Rollback -JournalEntryIds ($txIds -join ',') -WorkDir $workDir
    Assert-True ($byIdsRollback.ExitCode -eq 0) '按两个事务 ID 一次回滚成功'
    Assert-True (@($byIdsRollback.Result.modules).Count -eq 2) '回滚结果逐个列出两条事务'
    Assert-True ((Get-ItemProperty -Path $menuPath -Name MenuShowDelay).MenuShowDelay -eq $menuOriginal) '按 ID 回滚恢复了第一个模块的原值'
    Assert-True ((Get-ItemProperty -Path $mousePath -Name MouseSpeed).MouseSpeed -eq $mouseOriginal['MouseSpeed']) '按 ID 回滚恢复了第二个模块的原值'

    $journalByIds = Get-Content $journalFile -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($txId in $txIds) {
        $entry = @($journalByIds.transactions | Where-Object { [string]$_.id -eq $txId })[0]
        Assert-True ($null -ne $entry -and [bool]$entry.reverted) ("事务 {0} 已标记为已还原" -f $txId.Substring(0, 8))
    }

    # ---- 被中断的 Apply 可通过真实执行入口按事务 ID 回滚 ----
    # 强杀工作进程（超时或取消）会留下 state=Applying、hasChanges=false 但操作已落盘的记录。
    # 这里直接构造该形态，验证执行入口不再把它拒之门外。
    $interruptedApply = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($interruptedApply.ExitCode -eq 0) '再次应用 REG-13 成功'
    $interruptedId = [string]$interruptedApply.Result.modules[0].transactionId
    Assert-True (-not [string]::IsNullOrWhiteSpace($interruptedId)) '拿到待中断的事务 ID'

    $doc = Get-Content $journalFile -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($tx in $doc.transactions) {
        if ($tx.id -eq $interruptedId) { $tx.state = 'Applying'; $tx.hasChanges = $false; $tx.completedAt = $null }
    }
    [IO.File]::WriteAllText($journalFile, ($doc | ConvertTo-Json -Depth 64), (New-Object Text.UTF8Encoding($false)))

    $blockedReapply = Invoke-EngineExec -Action Apply -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($blockedReapply.ExitCode -ne 0) '中断事务未回滚前，执行入口拒绝重复应用'
    # 模块级失败的原因走每操作 detail（顶层 error 只有请求级拒绝才有，errors 数组对操作级失败也是空的）。
    # 主机侧据此回落生成给界面看的消息，见 EngineSession.ResolveWorkerFailureDetail。
    Assert-True ((@($blockedReapply.Result.modules[0].operations | ForEach-Object { $_.detail }) -join ' ') -match '未回滚') `
        '拒绝原因写入每操作 detail，供主机与界面展示'

    $recover = Invoke-EngineExec -Action Rollback -JournalEntryIds $interruptedId -WorkDir $workDir
    Assert-True ($recover.ExitCode -eq 0) '执行入口接受回滚被中断的事务'
    Assert-True ($recover.Result.ok) '中断事务回滚结果标记为成功'
    $restoredAfterInterrupt = (Get-ItemProperty -Path $menuPath -Name MenuShowDelay -ErrorAction SilentlyContinue).MenuShowDelay
    Assert-True ($restoredAfterInterrupt -eq $menuOriginal) ('中断事务回滚恢复了原始值: {0}' -f $restoredAfterInterrupt)
    $journalRecovered = Get-Content $journalFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $recoveredTx = @($journalRecovered.transactions | Where-Object { $_.id -eq $interruptedId })[0]
    Assert-True ($recoveredTx.state -eq 'Reverted') '中断事务回滚后被标记为已还原'

    # 真正非法的状态（已还原）仍然被拒绝，避免“放宽”变成“什么都不拦”。
    $reReverted = Invoke-EngineExec -Action Rollback -JournalEntryIds $interruptedId -WorkDir $workDir
    Assert-True ($reReverted.ExitCode -ne 0) '已还原事务仍被拒绝回滚'
    Assert-True ($reReverted.Result.errorCode -eq 'TransactionNotRollbackable') '已还原事务返回 TransactionNotRollbackable'

    Write-Host '[PASS] Engine exec tests completed.' -ForegroundColor Green
} finally {
    # 兜底恢复，避免测试中断时留下被修改的设置。
    if ($null -ne $menuOriginal) {
        Set-ItemProperty -Path $menuPath -Name MenuShowDelay -Value $menuOriginal -ErrorAction SilentlyContinue
    }
    Remove-Item Env:\BAIWINDOWSTOOLS_STATE_DIR -ErrorAction SilentlyContinue
    Remove-Item Env:\BAIWINDOWSTOOLS_LOGS_DIR -ErrorAction SilentlyContinue
    Remove-Item $workDir -Recurse -Force -ErrorAction SilentlyContinue
}
