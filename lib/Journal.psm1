# Journal.psm1 - durable schema-v2 transaction journal (Windows PowerShell 5.1 compatible)

$script:JournalPath = $null
$script:JournalBackupPath = $null
$script:JournalMutexName = $null
$script:JournalMutexTimeoutSeconds = 15
$script:JournalEngineVersion = '2.0.0'
$script:JournalCatalogVersion = '1.0.0'
$script:JournalDocument = $null
$script:JournalStates = @('Pending','Applying','Applied','RollingBack','Reverted','RecoveryRequired','Failed')

function Get-JournalUtcNow {
    return [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
}

function Get-JournalProperty {
    param($Object, [Parameter(Mandatory)][string]$Name, $Default = $null)
    if ($null -ne $Object -and $Object.PSObject.Properties[$Name]) { return $Object.$Name }
    return $Default
}

function Get-JournalDeterministicId {
    param([Parameter(Mandatory)][string]$Text)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
        $hash = $sha.ComputeHash($bytes)
        $hex = -join @($hash | ForEach-Object { $_.ToString('x2') })
        return 'legacy-' + $hex.Substring(0, 32)
    } finally {
        $sha.Dispose()
    }
}

function Get-JournalMutexName {
    param([Parameter(Mandatory)][string]$Path)
    $fullPath = [IO.Path]::GetFullPath($Path).ToUpperInvariant()
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($fullPath))
        $hex = -join @($hash | Select-Object -First 12 | ForEach-Object { $_.ToString('x2') })
        # Local\ is available to standard users and still coordinates all processes in this logon session.
        return 'Local\BaiWindowsTools.Journal.' + $hex
    } finally {
        $sha.Dispose()
    }
}

function Invoke-WithJournalMutex {
    param([Parameter(Mandatory)][scriptblock]$Action)
    if ([string]::IsNullOrWhiteSpace($script:JournalMutexName)) { throw 'Journal is not initialized; call Initialize-Journal first.' }
    $mutex = $null
    $acquired = $false
    try {
        $created = $false
        $mutex = New-Object Threading.Mutex($false, $script:JournalMutexName, [ref]$created)
        try {
            $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds($script:JournalMutexTimeoutSeconds))
        } catch [Threading.AbandonedMutexException] {
            $acquired = $true
        }
        if (-not $acquired) {
            throw "Timed out after $($script:JournalMutexTimeoutSeconds) seconds waiting for journal mutex '$($script:JournalMutexName)'."
        }
        return & $Action
    } finally {
        if ($mutex) {
            if ($acquired) { try { $mutex.ReleaseMutex() } catch { } }
            $mutex.Dispose()
        }
    }
}

function New-EmptyJournalDocument {
    return [pscustomobject][ordered]@{
        schemaVersion  = 2
        engineVersion  = $script:JournalEngineVersion
        catalogVersion = $script:JournalCatalogVersion
        updatedAt      = Get-JournalUtcNow
        transactions   = @()
    }
}

function ConvertTo-JournalUtcTimestamp {
    param($Value, [int]$FallbackIndex = 0)
    if (-not [string]::IsNullOrWhiteSpace([string]$Value)) {
        $parsed = [DateTimeOffset]::MinValue
        $styles = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
        if ([DateTimeOffset]::TryParse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$parsed)) {
            return $parsed.UtcDateTime.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        }
    }
    return ([DateTime]::SpecifyKind([DateTime]'1970-01-01', [DateTimeKind]::Utc).AddSeconds($FallbackIndex)).ToString('o', [Globalization.CultureInfo]::InvariantCulture)
}

function Convert-LegacyJournal {
    param([Parameter(Mandatory)][AllowEmptyCollection()]$Entries)
    $transactions = @()
    $entryIndex = -1
    foreach ($entry in @($Entries)) {
        $entryIndex++
        $moduleId = [string](Get-JournalProperty $entry 'module' '')
        $action = ([string](Get-JournalProperty $entry 'action' 'apply')).ToLowerInvariant()
        if ($action -notin @('apply','rollback')) { $action = 'apply' }
        $timestamp = ConvertTo-JournalUtcTimestamp -Value (Get-JournalProperty $entry 'ts' $null) -FallbackIndex $entryIndex
        $legacyId = [string](Get-JournalProperty $entry 'id' '')
        $id = if ([string]::IsNullOrWhiteSpace($legacyId)) {
            Get-JournalDeterministicId -Text ("{0}|{1}|{2}|{3}" -f $entryIndex, $moduleId, $action, $timestamp)
        } else { $legacyId }
        $ok = [bool](Get-JournalProperty $entry 'ok' $false)
        $hasChanges = if ($entry.PSObject.Properties['hasChanges']) { [bool]$entry.hasChanges } else { $ok }
        $reverted = [bool](Get-JournalProperty $entry 'reverted' $false)
        if ($reverted -or ($action -eq 'rollback' -and $ok)) { $state = 'Reverted' }
        elseif ($ok) { $state = 'Applied' }
        elseif ($hasChanges) { $state = 'RecoveryRequired' }
        else { $state = 'Failed' }

        $ops = @()
        $opIndex = -1
        foreach ($legacyOp in @(Get-JournalProperty $entry 'ops' @())) {
            $opIndex++
            $provider = [string](Get-JournalProperty $legacyOp 'provider' (Get-JournalProperty $legacyOp 'type' 'unknown'))
            $operationId = [string](Get-JournalProperty $legacyOp 'operationId' '')
            if ([string]::IsNullOrWhiteSpace($operationId)) { $operationId = "legacy:${id}:$opIndex" }
            $skipped = [bool](Get-JournalProperty $legacyOp 'skipped' $false)
            $opOk = [bool](Get-JournalProperty $legacyOp 'ok' $false)
            if ($skipped) { $opStatus = 'Skipped' }
            elseif ($opOk -and $action -eq 'rollback') { $opStatus = 'Reverted' }
            elseif ($opOk) { $opStatus = 'Applied' }
            else { $opStatus = 'Failed' }
            $detail = [string](Get-JournalProperty $legacyOp 'detail' '')
            $ops += [pscustomobject][ordered]@{
                operationId = $operationId
                provider    = $provider
                type        = $provider
                target      = [string](Get-JournalProperty $legacyOp 'target' '')
                before      = Get-JournalProperty $legacyOp 'before' $null
                after       = Get-JournalProperty $legacyOp 'after' $null
                status      = $opStatus
                error       = if ($opOk -or $skipped) { $null } else { $detail }
                detail      = $detail
                startedAt   = $timestamp
                completedAt = $timestamp
                skipped     = $skipped
                rollback    = Get-JournalProperty $legacyOp 'rollback' $null
            }
        }
        $transactions += [pscustomobject][ordered]@{
            id            = $id
            requestId     = $id
            moduleId      = $moduleId
            action        = $action
            state         = $state
            targetUserSid = $null
            startedAt     = $timestamp
            completedAt   = $timestamp
            confirmedRisk = $null
            hasChanges    = $hasChanges
            reverted      = $reverted -or ($state -eq 'Reverted')
            ops           = @($ops)
        }
    }
    $doc = New-EmptyJournalDocument
    $doc.transactions = @($transactions)
    return $doc
}

function Assert-JournalDocument {
    param([Parameter(Mandatory)]$Document, [string]$Source = 'journal')
    if ($Document -is [Array]) { throw "$Source uses a legacy array and must be migrated before validation." }
    foreach ($name in @('schemaVersion','engineVersion','catalogVersion','updatedAt','transactions')) {
        if (-not $Document.PSObject.Properties[$name]) { throw "$Source is incompatible: missing '$name'." }
    }
    if ([int]$Document.schemaVersion -ne 2) { throw "$Source schemaVersion '$($Document.schemaVersion)' is unsupported; only schemaVersion 2 is accepted." }
    if ([string]::IsNullOrWhiteSpace([string]$Document.engineVersion)) { throw "$Source is incompatible: engineVersion is empty." }
    if ([string]::IsNullOrWhiteSpace([string]$Document.catalogVersion)) { throw "$Source is incompatible: catalogVersion is empty." }
    if (-not [string]::IsNullOrWhiteSpace($script:JournalCatalogVersion) -and [string]$Document.catalogVersion -ne $script:JournalCatalogVersion) {
        throw "$Source catalogVersion '$($Document.catalogVersion)' is incompatible with current catalogVersion '$($script:JournalCatalogVersion)'."
    }
    foreach ($tx in @($Document.transactions)) {
        foreach ($name in @('id','requestId','moduleId','action','state','targetUserSid','startedAt','completedAt','confirmedRisk','hasChanges','reverted','ops')) {
            if (-not $tx.PSObject.Properties[$name]) { throw "$Source transaction is incompatible: missing '$name'." }
        }
        if ([string]::IsNullOrWhiteSpace([string]$tx.id)) { throw "$Source contains a transaction with an empty id." }
        if ($script:JournalStates -notcontains [string]$tx.state) { throw "$Source transaction '$($tx.id)' has unsupported state '$($tx.state)'." }
        if ([string]$tx.action -notin @('apply','rollback')) { throw "$Source transaction '$($tx.id)' has unsupported action '$($tx.action)'." }
        foreach ($op in @($tx.ops)) {
            foreach ($name in @('operationId','provider','type','target','before','after','status','error','detail','startedAt','completedAt')) {
                if (-not $op.PSObject.Properties[$name]) { throw "$Source operation in transaction '$($tx.id)' is incompatible: missing '$name'." }
            }
            if ([string]::IsNullOrWhiteSpace([string]$op.operationId)) { throw "$Source transaction '$($tx.id)' contains an operation with an empty operationId." }
        }
    }
}

function Read-JournalFileUnlocked {
    param([Parameter(Mandatory)][string]$Path, [switch]$AllowLegacy)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        $raw = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    } catch {
        throw "Unable to read journal '$Path': $($_.Exception.Message)"
    }
    if ([string]::IsNullOrWhiteSpace($raw)) { throw "Journal '$Path' is empty or corrupt; the file was preserved." }
    try {
        $parsed = $raw | ConvertFrom-Json -ErrorAction Stop
    } catch {
        throw "Journal '$Path' contains invalid JSON and was preserved: $($_.Exception.Message)"
    }
    if ($raw.TrimStart().StartsWith('[')) {
        if (-not $AllowLegacy) { throw "Journal '$Path' uses the legacy array schema." }
        return [pscustomobject]@{ IsLegacy = $true; Document = (Convert-LegacyJournal -Entries @($parsed)) }
    }
    try {
        Assert-JournalDocument -Document $parsed -Source $Path
    } catch {
        throw "$($_.Exception.Message) The file was preserved. If journal.json.bak is valid, run Restore-JournalBackup explicitly."
    }
    return [pscustomobject]@{ IsLegacy = $false; Document = $parsed }
}

function Write-JournalAtomicUnlocked {
    param([Parameter(Mandatory)]$Document, [switch]$NoBackup)
    Assert-JournalDocument -Document $Document -Source 'journal data'
    $Document.updatedAt = Get-JournalUtcNow
    $json = $Document | ConvertTo-Json -Depth 64
    $tmpPath = $script:JournalPath + '.tmp'
    $encoding = New-Object Text.UTF8Encoding($false)
    $stream = $null
    try {
        $stream = New-Object IO.FileStream($tmpPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::WriteThrough)
        $bytes = $encoding.GetBytes($json)
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
        $stream.Dispose()
        $stream = $null

        if (Test-Path -LiteralPath $script:JournalPath) {
            if ($NoBackup) {
                # .NET Framework's File.Replace rejects a null backup path on some Windows builds.
                # Use a disposable backup so replacement remains atomic while journal.json.bak is untouched.
                $discardPath = $script:JournalPath + '.restore-old'
                try {
                    [IO.File]::Replace($tmpPath, $script:JournalPath, $discardPath, $true)
                } finally {
                    if (Test-Path -LiteralPath $discardPath) { Remove-Item -LiteralPath $discardPath -Force -ErrorAction SilentlyContinue }
                }
            } else {
                [IO.File]::Replace($tmpPath, $script:JournalPath, $script:JournalBackupPath, $true)
            }
        } else {
            [IO.File]::Move($tmpPath, $script:JournalPath)
        }
        $script:JournalDocument = $Document
    } catch {
        throw "Atomic journal save failed for '$($script:JournalPath)': $($_.Exception.Message)"
    } finally {
        if ($stream) { $stream.Dispose() }
        if (Test-Path -LiteralPath $tmpPath) { Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue }
    }
}

function Get-CurrentJournalUnlocked {
    $loaded = Read-JournalFileUnlocked -Path $script:JournalPath -AllowLegacy
    if ($null -eq $loaded) {
        $doc = New-EmptyJournalDocument
        Write-JournalAtomicUnlocked -Document $doc
        return $doc
    }
    if ($loaded.IsLegacy) {
        # Atomic replacement makes the original legacy bytes journal.json.bak.
        Write-JournalAtomicUnlocked -Document $loaded.Document
        return $loaded.Document
    }
    $script:JournalDocument = $loaded.Document
    return $loaded.Document
}

function Initialize-Journal {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$StateDir,
        [string]$EngineVersion = '2.0.0',
        [string]$CatalogVersion = '1.0.0',
        [ValidateRange(1,300)][int]$MutexTimeoutSeconds = 15
    )
    if (-not (Test-Path -LiteralPath $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }
    $script:JournalPath = Join-Path $StateDir 'journal.json'
    $script:JournalBackupPath = $script:JournalPath + '.bak'
    $script:JournalEngineVersion = $EngineVersion
    $script:JournalCatalogVersion = $CatalogVersion
    $script:JournalMutexTimeoutSeconds = $MutexTimeoutSeconds
    $script:JournalMutexName = Get-JournalMutexName -Path $script:JournalPath
    $script:JournalDocument = $null
    Invoke-WithJournalMutex { $null = Get-CurrentJournalUnlocked }
}

function Add-JournalCompatAliases {
    # Compatibility view: callers predating v2 (Tui rollback center) read 'module' and 'ts'.
    param($Transaction)
    if ($null -eq $Transaction) { return $Transaction }
    if (-not $Transaction.PSObject.Properties['module']) {
        Add-Member -InputObject $Transaction -NotePropertyName module -NotePropertyValue ([string]$Transaction.moduleId)
    }
    if (-not $Transaction.PSObject.Properties['ts']) {
        Add-Member -InputObject $Transaction -NotePropertyName ts -NotePropertyValue ([string]$Transaction.startedAt)
    }
    return $Transaction
}

function Get-Journal {
    $doc = Invoke-WithJournalMutex { Get-CurrentJournalUnlocked }
    $compat = @()
    foreach ($tx in @($doc.transactions)) { $compat += Add-JournalCompatAliases -Transaction $tx }
    return $compat
}

function Save-Journal {
    param([Parameter(Mandatory)][AllowEmptyCollection()]$Entries)
    $flat = @()
    foreach ($entry in @($Entries)) {
        if ($entry -is [Array]) { $flat += @($entry) } else { $flat += $entry }
    }
    Invoke-WithJournalMutex {
        $doc = Get-CurrentJournalUnlocked
        $doc.transactions = @($flat)
        Write-JournalAtomicUnlocked -Document $doc
    }
}

function Add-JournalEntry {
    param([Parameter(Mandatory)]$Entry)
    Invoke-WithJournalMutex {
        $doc = Get-CurrentJournalUnlocked
        $doc.transactions = @($doc.transactions) + @($Entry)
        Write-JournalAtomicUnlocked -Document $doc
    }
}

function Get-DefaultTargetUserSid {
    try { return [Security.Principal.WindowsIdentity]::GetCurrent().User.Value } catch { return $null }
}

function Begin-JournalTransaction {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ModuleId,
        [Parameter(Mandatory)][ValidateSet('apply','rollback')][string]$Action,
        [string]$RequestId,
        [string]$TargetUserSid,
        $ConfirmedRisk,
        [string]$SourceTransactionId
    )
    if ([string]::IsNullOrWhiteSpace($RequestId)) { $RequestId = [guid]::NewGuid().ToString() }
    if (-not $PSBoundParameters.ContainsKey('TargetUserSid')) { $TargetUserSid = Get-DefaultTargetUserSid }
    $now = Get-JournalUtcNow
    $tx = [pscustomobject][ordered]@{
        id            = [guid]::NewGuid().ToString()
        requestId     = $RequestId
        moduleId      = $ModuleId
        action        = $Action
        state         = 'Pending'
        targetUserSid = $TargetUserSid
        startedAt     = $now
        completedAt   = $null
        confirmedRisk = $ConfirmedRisk
        hasChanges    = $false
        reverted      = $false
        ops           = @()
    }
    if (-not [string]::IsNullOrWhiteSpace($SourceTransactionId)) {
        $tx | Add-Member -NotePropertyName sourceTransactionId -NotePropertyValue $SourceTransactionId
    }
    Add-JournalEntry -Entry $tx
    return $tx
}

function Commit-JournalOperation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TransactionId,
        [Parameter(Mandatory)][string]$OperationId,
        [Parameter(Mandatory)][string]$Provider,
        [string]$Target = '',
        $Before = $null,
        $After = $null,
        [Parameter(Mandatory)][string]$Status,
        [AllowNull()][string]$Error = $null,
        [AllowNull()][string]$Detail = '',
        [string]$StartedAt,
        [AllowNull()][string]$CompletedAt = $null,
        $Rollback = $null,
        [bool]$Skipped = $false
    )
    if ([string]::IsNullOrWhiteSpace($OperationId)) { throw 'OperationId cannot be empty.' }
    if ([string]::IsNullOrWhiteSpace($StartedAt)) { $StartedAt = Get-JournalUtcNow }
    $record = [pscustomobject][ordered]@{
        operationId = $OperationId
        provider    = $Provider
        type        = $Provider
        target      = [string]$Target
        before      = $Before
        after       = $After
        status      = $Status
        error       = $Error
        detail      = $Detail
        startedAt   = $StartedAt
        completedAt = $CompletedAt
        skipped     = $Skipped
        rollback    = $Rollback
    }
    Invoke-WithJournalMutex {
        $doc = Get-CurrentJournalUnlocked
        $tx = @($doc.transactions | Where-Object { $_.id -eq $TransactionId })
        if ($tx.Count -ne 1) { throw "Journal transaction '$TransactionId' was not found uniquely." }
        $newOps = @()
        $replaced = $false
        foreach ($existing in @($tx[0].ops)) {
            if ($existing.operationId -eq $OperationId) {
                if ($replaced) { throw "Transaction '$TransactionId' contains duplicate operationId '$OperationId'." }
                $newOps += $record
                $replaced = $true
            } else { $newOps += $existing }
        }
        if (-not $replaced) { $newOps += $record }
        $tx[0].ops = @($newOps)
        Write-JournalAtomicUnlocked -Document $doc
    }
    return $record
}

function Update-JournalOperation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TransactionId,
        [Parameter(Mandatory)][string]$OperationId,
        [Parameter(Mandatory)][string]$Provider,
        [string]$Target = '', $Before = $null, $After = $null,
        [Parameter(Mandatory)][string]$Status,
        [AllowNull()][string]$Error = $null, [AllowNull()][string]$Detail = '',
        [string]$StartedAt, [AllowNull()][string]$CompletedAt = $null,
        $Rollback = $null, [bool]$Skipped = $false
    )
    return Commit-JournalOperation @PSBoundParameters
}

function Set-JournalTransactionState {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TransactionId,
        [Parameter(Mandatory)][ValidateSet('Pending','Applying','Applied','RollingBack','Reverted','RecoveryRequired','Failed')][string]$State,
        [Nullable[bool]]$HasChanges,
        [AllowNull()][string]$CompletedAt = $null
    )
    Invoke-WithJournalMutex {
        $doc = Get-CurrentJournalUnlocked
        $tx = @($doc.transactions | Where-Object { $_.id -eq $TransactionId })
        if ($tx.Count -ne 1) { throw "Journal transaction '$TransactionId' was not found uniquely." }
        $tx[0].state = $State
        if ($null -ne $HasChanges) { $tx[0].hasChanges = [bool]$HasChanges }
        $tx[0].reverted = ($State -eq 'Reverted')
        if ($State -in @('Applied','Reverted','RecoveryRequired','Failed')) {
            if ([string]::IsNullOrWhiteSpace($CompletedAt)) { $CompletedAt = Get-JournalUtcNow }
            $tx[0].completedAt = $CompletedAt
        } else {
            $tx[0].completedAt = $null
        }
        Write-JournalAtomicUnlocked -Document $doc
    }
}

function Get-RecoveryTransactions {
    <#
    .SYNOPSIS
        返回需要人工处理的事务：被中断的 Apply（Pending/Applying/RollingBack）与部分失败的 RecoveryRequired。
    .NOTES
        与 Test-JournalApplyActive 共用同一判定，因此这里列出的每一条都确实可以按事务 ID 回滚，
        不会出现“报了需要恢复却没有回滚入口”的死结。
    #>
    return @(Get-Journal | Where-Object {
        (Test-JournalApplyActive -Transaction $_) -and [string]$_.state -ne 'Applied'
    })
}

function Restore-JournalBackup {
    [CmdletBinding()]
    param()
    Invoke-WithJournalMutex {
        if (-not (Test-Path -LiteralPath $script:JournalBackupPath)) { throw "Journal backup '$($script:JournalBackupPath)' does not exist." }
        $loaded = Read-JournalFileUnlocked -Path $script:JournalBackupPath -AllowLegacy
        $doc = $loaded.Document
        # Explicit restore replaces main atomically but leaves the known-good .bak untouched.
        Write-JournalAtomicUnlocked -Document $doc -NoBackup
        return $doc
    }
}

function Test-JournalApplyActive {
    <#
    .SYNOPSIS
        判断一条 Apply 事务是否仍代表“尚未还原的变更”（含被中断的事务）。
    .NOTES
        引擎只在 Apply 跑完时才写 hasChanges，所以被强杀的 Apply 里 hasChanges 仍是 false：
        那个字段的含义是“这次 Apply 没有正常收尾”，不是“系统没被改过”。而账本里已落盘的
        非跳过操作代表真实发生过的修改，必须照样能回滚，也必须继续挡住重复 Apply——否则新的
        Apply 会把已被改过的值当成“原值”捕获，最初的原始快照就再也拿不回来。

        因此判定依据是 state 加已落盘操作，而不是 hasChanges。这是“未还原”语义的唯一实现，
        Get-ModuleLastApply / Get-ModuleApplyCount / Get-JournalSummary / Get-RecoveryTransactions
        与只读接口都调用它，避免各处各写一套后互相矛盾。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Transaction)

    if (-not $Transaction.PSObject.Properties['action']) { return $false }
    if ([string]$Transaction.action -ne 'apply') { return $false }
    if ($Transaction.PSObject.Properties['reverted'] -and [bool]$Transaction.reverted) { return $false }

    $state = if ($Transaction.PSObject.Properties['state']) { [string]$Transaction.state } else { '' }
    if ($state -eq 'Reverted') { return $false }

    $hasRecordedOp = @($Transaction.ops | Where-Object {
        -not ($_.PSObject.Properties['skipped'] -and [bool]$_.skipped)
    }).Count -gt 0

    if ([string]::IsNullOrWhiteSpace($state)) {
        # 兼容没有 state 字段的历史形态（旧版数组账本迁移前）。
        $hasChanges = if ($Transaction.PSObject.Properties['hasChanges']) { [bool]$Transaction.hasChanges } else { [bool]$Transaction.ok }
        return $hasChanges
    }

    # 中断状态：只有确实落盘了操作才算“有变更可还原”。没有任何操作记录说明工作进程在首次
    # 操作提交前就被杀掉了，系统没被改过，此时不该谎报需要恢复。
    if ($state -in @('Pending','Applying','RollingBack')) { return $hasRecordedOp }

    if ($state -eq 'RecoveryRequired') { return $true }

    if ($state -eq 'Applied') {
        $hasChanges = if ($Transaction.PSObject.Properties['hasChanges']) { [bool]$Transaction.hasChanges } else { $true }
        return $hasChanges
    }

    # Failed 等：没有任何操作被成功写回，没有可还原的变更。
    return $false
}

function Get-ModuleLastApply {
    param([Parameter(Mandatory)][string]$ModuleId)
    $entries = @(Get-Journal)
    for ($i = $entries.Count - 1; $i -ge 0; $i--) {
        $entry = $entries[$i]
        $entryModuleId = if ($entry.PSObject.Properties['moduleId']) { [string]$entry.moduleId } else { [string]$entry.module }
        if ($entryModuleId -eq $ModuleId -and (Test-JournalApplyActive -Transaction $entry)) { return $entry }
    }
    return $null
}

function Get-ModuleApplyCount {
    param([Parameter(Mandatory)][string]$ModuleId)
    return @((Get-Journal) | Where-Object {
        $entryModuleId = if ($_.PSObject.Properties['moduleId']) { [string]$_.moduleId } else { [string]$_.module }
        $entryModuleId -eq $ModuleId -and (Test-JournalApplyActive -Transaction $_)
    }).Count
}

function New-JournalEntry {
    param(
        [Parameter(Mandatory)][string]$ModuleId,
        [Parameter(Mandatory)][ValidateSet('apply','rollback')][string]$Action,
        [Parameter(Mandatory)][AllowEmptyCollection()]$Ops
    )
    $now = Get-JournalUtcNow
    return [pscustomobject][ordered]@{
        id=[guid]::NewGuid().ToString(); requestId=[guid]::NewGuid().ToString(); moduleId=$ModuleId
        action=$Action; state='Applied'; targetUserSid=(Get-DefaultTargetUserSid); startedAt=$now; completedAt=$now
        confirmedRisk=$null; hasChanges=$false; reverted=$false; ops=@($Ops)
    }
}

function Get-JournalSummary {
    $entries = @(Get-Journal)
    $active = @($entries | Where-Object { Test-JournalApplyActive -Transaction $_ })
    return [pscustomobject]@{ Total=$entries.Count; ActiveApps=$active.Count }
}

function Get-JournalTransactionById {
    <#
    .SYNOPSIS
        按不可变事务 ID 查询账本记录。
    .NOTES
        历史页回滚必须按事务 ID 定位，不能按模块 ID 猜“最近一次”，否则升级、排序或
        并发操作后可能回滚错对象。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$TransactionId)

    foreach ($entry in @(Get-Journal)) {
        if ([string]$entry.id -eq $TransactionId) { return $entry }
    }
    return $null
}

function Remove-JournalRevertedTransactions {
    <#
    .SYNOPSIS
        清理账本里不再代表「未还原变更」的记录，返回删除前后的统计。
    .DESCRIPTION
        账本是逐操作落盘、且每次提交都整文件原子重写，因此会随使用不断变大。已还原的记录不可能再被
        回滚，删掉不损失任何回滚能力，只损失审计历史。

        删除规则只有一条，而且完全复用引擎自己的判定——`Test-JournalApplyActive` 是「尚未还原」的
        唯一实现（见它自己的说明），所以这里的判断不会与执行器/界面产生第二套语义：

          * `Test-JournalApplyActive` 为真的一律**保留**：它们代表仍待还原的真实变更，删掉就等于
            丢掉了唯一的回滚依据。这条是硬约束，任何参数都不能覆盖。
          * 其余 Apply 记录可以删：已还原、失败且无改动、以及空操作（全部操作被跳过）的记录。
          * 回滚记录：已还原的直接删；状态不是 Reverted 的回滚记录是一次「回滚出过问题」的痕迹，
            默认保留，只有显式传入 `-IncludeProblemRecords` 才一并删除。

        没有任何记录需要删除时不会重写文件——避免无谓地用当前内容覆盖 journal.json.bak。
        一旦真的重写，`Write-JournalAtomicUnlocked` 会把改前的文件写成 journal.json.bak。
    .PARAMETER IncludeProblemRecords
        连「状态非 Reverted 的回滚记录」也删除。这类记录不携带可还原的变更，删掉不影响回滚能力，
        但它们记录了某次回滚出现过问题，默认保留以便事后追查。
    .EXAMPLE
        $result = Remove-JournalRevertedTransactions
        "删除 $($result.Removed) 条，保留 $($result.Kept) 条"
    #>
    [CmdletBinding()]
    param([switch]$IncludeProblemRecords)

    return Invoke-WithJournalMutex {
        $doc = Get-CurrentJournalUnlocked
        $before = @($doc.transactions)
        $keep = @()
        $removedReverted = 0
        $removedNoChange = 0
        $removedProblem = 0

        foreach ($tx in $before) {
            if (Test-JournalApplyActive -Transaction $tx) { $keep += $tx; continue }

            $reverted = $tx.PSObject.Properties['reverted'] -and [bool]$tx.reverted
            if ($reverted) { $removedReverted++; continue }

            $action = if ($tx.PSObject.Properties['action']) { [string]$tx.action } else { '' }
            if ($action -eq 'apply') { $removedNoChange++; continue }

            if ($IncludeProblemRecords) { $removedProblem++; continue }
            $keep += $tx
        }

        $removedTotal = $removedReverted + $removedNoChange + $removedProblem
        if ($removedTotal -gt 0) {
            $doc.transactions = @($keep)
            Write-JournalAtomicUnlocked -Document $doc
        }

        return [pscustomobject]@{
            Before              = $before.Count
            After               = $keep.Count
            Removed             = $removedTotal
            Kept                = $keep.Count
            RemovedReverted     = $removedReverted
            RemovedNoChange     = $removedNoChange
            RemovedProblem      = $removedProblem
            Rewritten           = ($removedTotal -gt 0)
            Path                = $script:JournalPath
            BackupPath          = $script:JournalBackupPath
        }
    }
}

function Get-JournalPath {
    <#
    .SYNOPSIS
        返回当前账本文件路径（只读访问器，供界面与状态查询上报位置）。
    #>
    [CmdletBinding()]
    param()
    return $script:JournalPath
}

Export-ModuleMember -Function Initialize-Journal, Get-Journal, Save-Journal, Add-JournalEntry,
    Get-ModuleLastApply, Get-ModuleApplyCount, New-JournalEntry, Get-JournalSummary,
    Begin-JournalTransaction, Commit-JournalOperation, Update-JournalOperation,
    Set-JournalTransactionState, Get-RecoveryTransactions, Restore-JournalBackup,
    Get-JournalTransactionById, Get-JournalPath, Test-JournalApplyActive,
    Remove-JournalRevertedTransactions
