#Requires -Version 5.1
<#
.SYNOPSIS
    BaiWindowsTools 写操作执行入口（Apply / Rollback / CreateRestorePoint）。

.DESCRIPTION
    由管理员执行服务（BaiWindowsTools.EngineHost）以固定脚本路径调用。执行任何系统变更之前，
    这里会完成全部校验并失败关闭（fail closed）：

      * 模块 ID 必须存在于目录中（未知 ID 直接拒绝）
      * 锁定模块（无法完全可逆）一律拒绝
      * 高风险模块必须出现在 -ConfirmedRiskIds 中（执行器只记录确认，强制在这里）
      * 交互式模块（DNS / AppX 勾选）在本阶段拒绝，需要专用界面提供选项
      * 目标用户 SID 与当前进程不一致时拒绝，避免改到错误账户的 HKCU

    结果通过两个文件回报：
      * -EventPath ：JSONL 进度事件（追加写入并即时刷新，供调用方实时转发）
      * -ResultPath：最终结果 JSON

    退出码：0 成功；3 失败（失败详情写入结果文件）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Apply', 'Rollback', 'CreateRestorePoint')]
    [string]$Action,

    [string[]]$ModuleIds,
    # Rollback 可直接指定不可变事务 ID；历史页必须使用它，避免按模块猜“最近一次”。
    [string[]]$JournalEntryIds,
    [string[]]$ConfirmedRiskIds,

    [ValidateSet('Required', 'AttemptAndContinueOnFailure', 'Skip')]
    [string]$RestorePointPolicy = 'Required',

    [string]$RequestId,
    [string]$TargetUserSid,

    # 交互式操作（DNS 切换、AppX 勾选）所需的选项，JSON 文件：{ "模块ID.opNN": { ... } }
    [string]$OptionsPath,

    [Parameter(Mandatory)][string]$EventPath,
    [string]$ResultPath
)

$ErrorActionPreference = 'Stop'

# 列表参数统一在这里拆开。
# `powershell -File` 传参**不做表达式解析**：调用方把数组写成 `a,b,c` 时，脚本拿到手的仍是一个字符串；
# 而写成 `a b c`（一个 id 一个参数）时，绑定器只把第一个给数组参数、其余落到后面的位置参数上——
# 实测第二个模块 id 被绑成了事务 ID，报「账本中不存在事务: GAM-03」。因此这里约定：
# **列表拼成一个逗号分隔的参数**，由本脚本拆开。单个 id / GUID 不含逗号，行为与以前完全一致。
$ModuleIds = @($ModuleIds | ForEach-Object { [string]$_ -split ',' } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$JournalEntryIds = @($JournalEntryIds | ForEach-Object { [string]$_ -split ',' } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$ConfirmedRiskIds = @($ConfirmedRiskIds | ForEach-Object { [string]$_ -split ',' } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })

try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

$toolRoot = $PSScriptRoot
if (-not $toolRoot) { $toolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }

Import-Module (Join-Path $toolRoot 'lib\Paths.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Admin.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Journal.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Modules.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\RestorePoint.psm1') -DisableNameChecking
Import-Module (Join-Path $toolRoot 'lib\Executor.psm1') -DisableNameChecking

$script:EventWriter = $null
$script:EngineVersion = '2.0.0'

function Write-EngineEvent {
    param(
        [Parameter(Mandatory)][string]$EventType,
        [ValidateSet('Information', 'Warning', 'Error')][string]$Level = 'Information',
        [string]$Message = '',
        [string]$ModuleId = '',
        [string]$OperationId = '',
        [hashtable]$Data
    )
    $payload = [ordered]@{
        eventType = $EventType
        level     = $Level
        timestamp = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        message   = $Message
    }
    if ($RequestId) { $payload.requestId = $RequestId }
    if ($ModuleId) { $payload.moduleId = $ModuleId }
    if ($OperationId) { $payload.operationId = $OperationId }
    if ($Data) { $payload.data = $Data }

    $line = $payload | ConvertTo-Json -Depth 6 -Compress
    # AutoFlush：调用方可能在进程运行期间就读取事件以实现实时进度。
    $script:EventWriter.WriteLine($line)
    $script:EventWriter.Flush()
}

function Write-Result {
    param([Parameter(Mandatory)][hashtable]$Payload)
    $json = $Payload | ConvertTo-Json -Depth 8 -Compress
    if ($ResultPath) {
        $parent = Split-Path -Parent $ResultPath
        if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        [System.IO.File]::WriteAllText($ResultPath, $json, (New-Object System.Text.UTF8Encoding($false)))
    }
    [Console]::Out.Write($json)
}

function Fail-Request {
    param([string]$Code, [string]$Message)
    Write-EngineEvent -EventType 'RequestFailed' -Level 'Error' -Message $Message -Data @{ errorCode = $Code }
    Write-Result @{ ok = $false; action = $Action; errorCode = $Code; error = $Message }
    if ($script:EventWriter) { $script:EventWriter.Dispose() }
    exit 3
}

$eventDir = Split-Path -Parent $EventPath
if ($eventDir -and -not (Test-Path $eventDir)) { New-Item -ItemType Directory -Path $eventDir -Force | Out-Null }
$script:EventWriter = New-Object System.IO.StreamWriter($EventPath, $true, (New-Object System.Text.UTF8Encoding($false)))
$script:EventWriter.AutoFlush = $true

# 交互式选项按 operationId 索引；用文件传递避免命令行引号与编码问题。
# 以 operationId 为键；使用大小写无关比较，避免目录或调用方改变大小写后误报“缺少选项”。
$script:OperationOptions = @{}
if ($OptionsPath) {
    if (-not (Test-Path $OptionsPath)) {
        Fail-Request -Code 'InvalidRequest' -Message ('选项文件不存在: ' + $OptionsPath)
    }
    try {
        $rawOptions = [System.IO.File]::ReadAllText($OptionsPath, (New-Object System.Text.UTF8Encoding($false)))
        if (-not [string]::IsNullOrWhiteSpace($rawOptions)) {
            $parsed = $rawOptions | ConvertFrom-Json
            foreach ($property in $parsed.PSObject.Properties) {
                $script:OperationOptions[$property.Name] = $property.Value
            }
        }
    } catch {
        Fail-Request -Code 'InvalidRequest' -Message ('选项文件解析失败: ' + $_.Exception.Message)
    }
}

try {
    $paths = Resolve-ToolPaths -ToolRoot $toolRoot -CreateStateDirectory
    $loadResult = Import-ToolModules -ConfigDir $paths.ConfigDir
    if (-not $loadResult.Ok) { Fail-Request -Code 'CatalogInvalid' -Message ('模块数据加载失败: ' + $loadResult.Error) }
    Initialize-Journal -StateDir $paths.StateDir -EngineVersion $script:EngineVersion -CatalogVersion $loadResult.CatalogVersion

    Write-EngineEvent -EventType 'RequestAccepted' -Message ("开始执行 {0}" -f $Action)

    # ---- 目标账户校验：绝不在错误的账户上修改用户级设置 ----
    if ($TargetUserSid) {
        $currentSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        if ($TargetUserSid -ne $currentSid) {
            Fail-Request -Code 'TargetUserMismatch' -Message ("请求目标用户 SID 与执行进程不一致，已拒绝以避免修改错误账户：请求 {0}，当前 {1}" -f $TargetUserSid, $currentSid)
        }
    }

    # ---- 还原点策略 ----
    if ($Action -ne 'CreateRestorePoint' -and $RestorePointPolicy -ne 'Skip') {
        Write-EngineEvent -EventType 'RestorePointStarted' -Message '正在创建系统还原点'
        $restoreResult = New-ToolRestorePoint -Description ("BaiWindowsTools {0} 前自动创建" -f $Action)
        if ($restoreResult.Ok) {
            Write-EngineEvent -EventType 'RestorePointCompleted' -Message $restoreResult.Detail
        } elseif ($RestorePointPolicy -eq 'Required') {
            Fail-Request -Code 'RestorePointFailed' -Message ('系统还原点创建失败，按策略中止本次执行：' + $restoreResult.Detail)
        } else {
            Write-EngineEvent -EventType 'RestorePointCompleted' -Level 'Warning' -Message ('还原点创建失败，按策略继续：' + $restoreResult.Detail)
        }
    } elseif ($RestorePointPolicy -eq 'Skip') {
        Write-EngineEvent -EventType 'Log' -Level 'Warning' -Message '按请求策略跳过系统还原点创建'
    }

    if ($Action -eq 'CreateRestorePoint') {
        $manual = New-ToolRestorePoint -Description 'BaiWindowsTools 手动创建'
        if (-not $manual.Ok) { Fail-Request -Code 'RestorePointFailed' -Message $manual.Detail }
        Write-EngineEvent -EventType 'JournalCommitted' -Message '还原点已创建（不产生回滚记录）'
        Write-Result @{ ok = $true; action = $Action; restorePoint = $manual.Detail; modules = @() }
        Write-EngineEvent -EventType 'RequestCompleted' -Message '请求完成'
        exit 0
    }

    # ---- 模块 / 事务选择校验（在任何系统变更之前）----
    $requested = @($ModuleIds | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
    $requestedTransactions = @($JournalEntryIds | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)

    if ($Action -eq 'Apply' -and $requested.Count -eq 0) {
        Fail-Request -Code 'InvalidRequest' -Message 'Apply 未指定任何模块'
    }
    if ($Action -eq 'Rollback' -and $requested.Count -eq 0 -and $requestedTransactions.Count -eq 0) {
        Fail-Request -Code 'InvalidRequest' -Message 'Rollback 既未指定模块，也未指定事务 ID'
    }
    # Apply 不接受事务 ID。出现这种情况几乎只有一种原因：调用方把一个 id 一个参数地传了列表，
    # 绑定器把多出来的值落到了 -JournalEntryIds 上。与其做出一个含义不明的请求，不如直接拒绝。
    if ($Action -eq 'Apply' -and $requestedTransactions.Count -gt 0) {
        Fail-Request -Code 'InvalidRequest' `
            -Message ("Apply 不接受事务 ID 参数（收到: {0}）。列表参数必须拼成一个逗号分隔的参数传递，不能一个 id 一个参数。" -f ($requestedTransactions -join ', '))
    }

    $resolved = @()
    foreach ($moduleId in $requested) {
        $module = Get-ModuleById -Modules $loadResult.Modules -Id $moduleId
        if (-not $module) { Fail-Request -Code 'UnknownModule' -Message ("目录中不存在模块: {0}" -f $moduleId) }

        if ($module.locked) {
            Fail-Request -Code 'ModuleLocked' -Message ("模块 {0} 无法保证完全可逆，执行引擎按设计拒绝运行" -f $moduleId)
        }

        if ($Action -eq 'Apply') {
            # 交互式操作必须带齐选项：DNS 需要网卡与服务器，AppX 需要勾选的包。
            # 缺少选项时明确拒绝，而不是让操作在半途因为空参数失败。
            foreach ($op in @($module.ops)) {
                if (-not $op.interactive) { continue }
                if (-not $script:OperationOptions.ContainsKey([string]$op.operationId)) {
                    Fail-Request -Code 'InteractiveOptionsRequired' `
                        -Message ("模块 {0} 的操作 {1} 需要交互式选项（DNS 网卡与服务器 / AppX 勾选的应用），本次请求未提供" -f $moduleId, $op.operationId)
                }
            }

            # 执行器只把确认写入账本，强制校验必须在这里完成。
            if ($module.needConfirm -and ($ConfirmedRiskIds -notcontains $moduleId)) {
                Fail-Request -Code 'ConfirmationRequired' -Message ("模块 {0} 属于高风险项，必须在 ConfirmedRiskIds 中显式确认" -f $moduleId)
            }

            $condition = Test-ModuleCondition -Module $module
            if (-not $condition.Ok) {
                Fail-Request -Code 'ConditionNotMet' -Message ("模块 {0} 的兼容条件不满足：{1}" -f $moduleId, $condition.Reason)
            }
        }

        $resolved += $module
    }

    # ---- 解析待处理任务 ----
    # Apply：每个模块一个任务；Rollback：优先按不可变事务 ID，未指定事务时才按模块回滚最近一次。
    $tasks = @()
    if ($Action -eq 'Apply') {
        foreach ($module in $resolved) {
            $tasks += [pscustomobject]@{ Module = $module; TransactionId = $null }
        }
    } elseif ($requestedTransactions.Count -gt 0) {
        foreach ($transactionId in $requestedTransactions) {
            $transaction = Get-JournalTransactionById -TransactionId $transactionId
            if ($null -eq $transaction) {
                Fail-Request -Code 'UnknownTransaction' -Message ("账本中不存在事务: {0}" -f $transactionId)
            }
            if ([string]$transaction.action -ne 'apply') {
                Fail-Request -Code 'InvalidTransaction' -Message ("事务 {0} 不是 Apply 事务，拒绝回滚" -f $transactionId)
            }
            # 中断事务（Pending/Applying）必须可回滚，否则工作进程被杀后系统改动就再也退不回去；
            # 判定与账本共用同一套语义，避免此处与执行器不一致。
            $rollbackable = [string]$transaction.state -in @('Applied','RecoveryRequired','RollingBack')
            if (-not $rollbackable) { $rollbackable = Test-JournalApplyActive -Transaction $transaction }
            if ($transaction.reverted -or -not $rollbackable) {
                Fail-Request -Code 'TransactionNotRollbackable' `
                    -Message ("事务 {0} 当前状态 {1} 不允许回滚" -f $transactionId, $transaction.state)
            }

            $module = Get-ModuleById -Modules $loadResult.Modules -Id ([string]$transaction.moduleId)
            if (-not $module) {
                Fail-Request -Code 'UnknownModule' `
                    -Message ("事务 {0} 属于模块 {1}，但当前目录中不存在该模块，拒绝回滚" -f $transactionId, $transaction.moduleId)
            }

            $tasks += [pscustomobject]@{ Module = $module; TransactionId = $transactionId }
        }
    } else {
        foreach ($module in $resolved) {
            $tasks += [pscustomobject]@{ Module = $module; TransactionId = $null }
        }
    }

    # ---- 逐个任务执行 ----
    $moduleResults = @()
    $errors = @()
    foreach ($task in $tasks) {
        $module = $task.Module
        Write-EngineEvent -EventType 'ModuleStarted' -ModuleId $module.id -Message ("开始处理 {0}" -f $module.id)
        $startedAt = [DateTime]::UtcNow

        if ($Action -eq 'Apply') {
            $outcome = Invoke-ModuleApply -Module $module -OpOverrides $script:OperationOptions -RequestId $RequestId `
                -TargetUserSid $TargetUserSid -ConfirmedRisk $ConfirmedRiskIds
        } elseif ($task.TransactionId) {
            $outcome = Invoke-TransactionRollback -Module $module -SourceTransactionId $task.TransactionId `
                -RequestId $RequestId -TargetUserSid $TargetUserSid
        } else {
            $outcome = Invoke-ModuleRollback -Module $module -RequestId $RequestId -TargetUserSid $TargetUserSid
        }

        $operations = @()
        foreach ($result in @($outcome.Results)) {
            $operations += [ordered]@{
                operationId = [string]$result.operationId
                type        = [string]$result.type
                target      = [string]$result.target
                ok          = [bool]$result.ok
                skipped     = [bool]($result.PSObject.Properties['skipped'] -and $result.skipped)
                detail      = [string]$result.detail
            }
            Write-EngineEvent -EventType 'OperationCompleted' -ModuleId $module.id `
                -OperationId ([string]$result.operationId) -Message ([string]$result.detail) `
                -Level $(if ($result.ok) { 'Information' } else { 'Error' }) `
                -Data @{ ok = [bool]$result.ok; type = [string]$result.type }
        }

        $appliedEntry = Get-ModuleLastApply -ModuleId $module.id
        $transactionId = if ($appliedEntry) { [string]$appliedEntry.id } else { '' }

        $status = if ($outcome.Ok) { 'Succeeded' } else { 'Failed' }
        if (-not $outcome.Ok) {
            # 模块级失败原因在逐操作结果里（模块级 Detail 通常为空），必须在这里收拢：
            # 只看 $outcome.Detail 会让 errors 为空，调用方最终只能拿到一句没有信息量的话。
            $failedOps = @($operations | Where-Object { -not $_.ok -and -not $_.skipped })
            $reason = if (-not [string]::IsNullOrEmpty([string]$outcome.Detail)) {
                [string]$outcome.Detail
            } elseif ($failedOps.Count -gt 0) {
                (($failedOps | ForEach-Object { "$($_.operationId): $($_.detail)" }) -join '; ')
            } else {
                '未产生任何操作结果'
            }
            $errors += ("{0}: {1}" -f $module.id, $reason)
        }

        $moduleResults += [ordered]@{
            moduleId      = $module.id
            status        = $status
            changed       = [bool]($Action -eq 'Apply' -and -not $module.readOnly)
            transactionId = $transactionId
            # 回滚时回报被回滚的源事务，历史页据此确认处理的是哪一条记录。
            sourceTransactionId = [string]$task.TransactionId
            durationMs    = [int]([DateTime]::UtcNow - $startedAt).TotalMilliseconds
            operations    = $operations
        }

        Write-EngineEvent -EventType 'ModuleCompleted' -ModuleId $module.id -Level $(if ($outcome.Ok) { 'Information' } else { 'Error' }) `
            -Message ("{0} 完成，状态 {1}" -f $module.id, $status) -Data @{ status = $status; transactionId = $transactionId }
        if ($transactionId) {
            Write-EngineEvent -EventType 'JournalCommitted' -ModuleId $module.id -Message '变更已写入事务账本' -Data @{ transactionId = $transactionId }
        }
    }

    $overallOk = @($moduleResults | Where-Object { $_.status -ne 'Succeeded' }).Count -eq 0
    Write-Result @{
        ok      = $overallOk
        action  = $Action
        modules = $moduleResults
        errors  = $errors
        # 回报实际收到的选择器，便于区分“调用方没传”与“入口没解析”两类问题。
        selectorModuleCount      = $requested.Count
        selectorTransactionCount = $requestedTransactions.Count
        taskCount                = $tasks.Count
        stateDirectory = $paths.StateDir
    }
    # 失败事件必须说明原因：此前固定写死 '请求结束'，界面就会显示“应用失败：请求结束”，
    # 用户拿不到任何可用信息（真正的原因只藏在进度事件和账本里）。
    $failureMessage = if ($overallOk) {
        '请求结束'
    } else {
        '执行未全部成功：' + ((@($errors | Select-Object -First 3) -join ' | '))
    }
    Write-EngineEvent -EventType $(if ($overallOk) { 'RequestCompleted' } else { 'RequestFailed' }) `
        -Level $(if ($overallOk) { 'Information' } else { 'Error' }) -Message $failureMessage
    exit $(if ($overallOk) { 0 } else { 3 })
} finally {
    if ($script:EventWriter) { $script:EventWriter.Dispose() }
}
