#Requires -Version 5.1
<#
.SYNOPSIS
    非注册表处理器的回滚语义测试。
.DESCRIPTION
    这些处理器（service / task / fsutil / powercfg / powerplan / dns / appxBackground / command）
    此前**没有任何测试**：OperationHandlers.Tests.ps1 只覆盖 registryAppend / registryEach / locked，
    TransactionRollback.Tests.ps1 只覆盖 registry。交接文档里“只有单元测试覆盖”的说法与实际不符，
    真机往返核验因此才成为必需——事实上它确实抓到了两个真机缺陷。

    本文件用**不需要管理员权限、也不改动系统**的方式锁住这些行为：
      * 用合成记录直接验证快照缺失的判定（哈希表构造，不触碰真实对象）；
      * 用不存在的服务/包触发真实的失败路径（Get-Service / Get-AppXPackage 查不到即返回，
        不写任何东西）；
      * 账本测试使用 %TEMP% 下的临时状态目录。
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking

$stateDir = Join-Path $env:TEMP ('BaiWindowsTools-HandlerRollback-' + [guid]::NewGuid())
$regRoot = 'HKCU:\Software\BaiWindowsToolsHandlerRollbackTest'
New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
Remove-Item $regRoot -Recurse -Force -ErrorAction SilentlyContinue
Initialize-Journal -StateDir $stateDir

$script:Passed = 0
function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    $script:Passed++
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

function Assert-Equal($Expected, $Actual, [string]$Message) {
    if ($Expected -ne $Actual) { throw "ASSERT FAILED: $Message (期望 '$Expected'，实际 '$Actual')" }
    $script:Passed++
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

try {
    # ---------- 1. DNS 地址族过滤：真机往返抓到的缺陷，必须有回归测试 ----------
    # 关键点：Get-DnsClientServerAddress 返回的 AddressFamily 是原始 UInt16（2 / 23）。
    # 曾用 -eq 'IPv4' 比较，恒为假 => 服务器列表捕获成空 => 回滚把静态 DNS 重置为 DHCP。
    $syntheticRecords = @(
        [pscustomobject]@{ AddressFamily = [uint16]2;  ServerAddresses = @('223.5.5.5', '223.6.6.6') },
        [pscustomobject]@{ AddressFamily = [uint16]23; ServerAddresses = @('fe80::1') }
    )
    $v4 = Select-DnsServerAddressesByFamily -Records $syntheticRecords -AddressFamily (Get-DnsAddressFamilyValue -Family 'IPv4')
    $v6 = Select-DnsServerAddressesByFamily -Records $syntheticRecords -AddressFamily (Get-DnsAddressFamilyValue -Family 'IPv6')
    Assert-Equal 2 $v4.Count 'AddressFamily 为 UInt16 时 IPv4 服务器能被取到（回归：曾恒为空）'
    Assert-Equal '223.5.5.5,223.6.6.6' ($v4 -join ',') 'UInt16 IPv4 记录取出的服务器地址正确'
    Assert-Equal 'fe80::1' ($v6 -join ',') 'UInt16 IPv6 记录取出的服务器地址正确'
    Assert-Equal 2 (Get-DnsAddressFamilyValue -Family 'IPv4') 'IPv4 地址族数值为 2'
    Assert-Equal 23 (Get-DnsAddressFamilyValue -Family 'IPv6') 'IPv6 地址族数值为 23'

    # 只有 IPv6 记录时，IPv4 必须为空（而不是把 IPv6 混进来）
    $onlyV6 = @([pscustomobject]@{ AddressFamily = [uint16]23; ServerAddresses = @('fe80::1') })
    Assert-Equal 0 @(Select-DnsServerAddressesByFamily -Records $onlyV6 -AddressFamily 2).Count '只有 IPv6 记录时不会把地址混进 IPv4'

    # ---------- 2. 快照缺失判定：状态为 Failed 且无快照 = 未写入过 = 无需还原 ----------
    # 这个判定一旦判错，一次失败的操作会把模块永久锁死（回滚报失败 -> RecoveryRequired ->
    # RecoveryRequired 按定义算“尚未还原” -> 模块再也无法 Apply）。
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = $null }) -Provider 'service') 'service 无快照判定为缺失'
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = @{ start = $null } }) -Provider 'service') 'service 缺 start 判定为缺失'
    Assert-True (-not (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = @{ start = 2 } }) -Provider 'service')) 'service 有 start 不算缺失'

    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = $null }) -Provider 'fsutil') 'fsutil 无快照判定为缺失'
    Assert-True (-not (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = @{ value = 0 } }) -Provider 'fsutil')) 'fsutil 原值为 0 不算缺失（0 是合法值）'
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = @{} }) -Provider 'powerplan') 'powerplan 缺 guid 判定为缺失'
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = @{ nic = '' } }) -Provider 'dns') 'dns 缺 nic 判定为缺失'
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = $null }) -Provider 'task') 'task 无快照判定为缺失'
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = @() }) -Provider 'appxBackground') 'appxBackground 空快照判定为缺失'
    Assert-True (-not (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = $null }) -Provider 'command')) 'command 的快照天然为空，不按“缺失”处理（还原依赖 rollback 命令）'
    # 还原点是「动作」而非「状态变更」：快照恒为 $null，永远没有东西需要还原。
    # 这条保证创建还原点失败时不会把模块卡在 RecoveryRequired（回滚开关里也没有 restorePoint 分支）。
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ before = $null }) -Provider 'restorePoint') 'restorePoint 按“无东西可还原”处理'
    Assert-True (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = $null; after = $null; status = 'Failed' }) -Provider 'restorePoint') '创建还原点失败不会被当成“回滚失败”而卡死模块'

    # ---------- 2b. 处理器返回的是哈希表：skipped 必须能被读到 ----------
    # Hashtable 的 PSObject.Properties 只暴露自身 .NET 属性，键不在其中，
    # 所以 $h.PSObject.Properties['skipped'] 恒为 $null。此前所有处理器返回的 skipped
    # 都被当成 $false：被跳过的操作记成“已应用”、把 hasChanges 置为 true，
    # 回滚时又用空快照去还原，最终把模块永久卡死（SVC-01 真机就是如此）。
    $hashtableResult = @{ ok = $true; skipped = $true; type = 'service' }
    Assert-True ($null -eq $hashtableResult.PSObject.Properties['skipped']) '前提：哈希表的 PSObject.Properties 读不到键（这是缺陷的根源）'
    Assert-True ([bool](Get-OperationResultProperty -Result $hashtableResult -Name 'skipped' -Default $false)) '哈希表的 skipped 能被兼容访问器读到'
    Assert-Equal 'service' (Get-OperationResultProperty -Result $hashtableResult -Name 'type' -Default '') '哈希表的其他字段同样能读到'
    Assert-True (-not [bool](Get-OperationResultProperty -Result $hashtableResult -Name 'missingField' -Default $false)) '缺失字段返回默认值'
    $psObjectResult = [pscustomobject]@{ ok = $true; skipped = $true }
    Assert-True ([bool](Get-OperationResultProperty -Result $psObjectResult -Name 'skipped' -Default $false)) 'pscustomobject 也照常读取'

    # ---------- 2c. “没有东西需要还原”的判定 ----------
    Assert-True (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = $null; after = $null; status = 'Skipped' }) -Provider 'service') '跳过的服务操作（无快照无后置状态）无需还原'
    Assert-True (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = $null; after = $null; status = 'Applied' }) -Provider 'service') '历史记录里被误记成 Applied 的跳过操作同样无需还原'
    Assert-True (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = $null; after = $null; status = 'Failed' }) -Provider 'service') '失败且无快照的操作无需还原'
    Assert-True (-not (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = $null; after = 'Disabled'; status = 'Applied' }) -Provider 'service')) '有后置状态却缺快照：确实改过，不能短路，必须如实报失败'
    Assert-True (-not (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = @{ start = 2 }; after = 'Disabled'; status = 'Applied' }) -Provider 'service')) '有快照的操作照常走还原路径'
    Assert-True (-not (Test-OperationNothingToUndo -Record ([pscustomobject]@{ before = $null; after = $null; status = 'Applied' }) -Provider 'command')) 'command 永不短路（还原依赖 rollback 命令）'

    # ---------- 3. DNS 回滚的失败关闭：静态 DNS 却没有地址快照时必须拒绝，不能重置为 DHCP ----------
    # 这正是 AddressFamily 比较写错时的真实后果（抹掉用户静态配置并报告成功），
    # 因此这里锁死“宁可拒绝也不猜”。守卫在任何 cmdlet 之前返回，不会触碰本机网卡。
    $dnsUndo = & (Get-Module Executor) {
        Undo-DnsOp -OpRecord ([pscustomobject]@{ before = @{ nic = 'BwtNoSuchAdapter'; staticV4 = $true; staticV6 = $false; v4 = @(); v6 = @() } })
    }
    Assert-True (-not $dnsUndo.ok) '静态 DNS 但快照无地址时，回滚拒绝执行而不是重置为 DHCP'
    Assert-True ($dnsUndo.detail -match '拒绝重置为 DHCP') '拒绝原因明确指出不会重置为 DHCP'

    # ---------- 3b. powercfg 回滚的失败关闭与读回核对 ----------
    # 未记录原计划 GUID 时不能回落到“当前计划”：那等于把原值写进一个当时无关的计划却报成功。
    # 所有守卫都在调用 powercfg 之前返回，不会改动本机电源设置。
    $powerCfgNoScheme = & (Get-Module Executor) {
        Undo-PowerCfgOp -OpRecord ([pscustomobject]@{ before = @{ ac = 1; dc = 1 } }) `
            -OpDef ([pscustomobject]@{ subgroup = '2a737441-1930-4402-8d77-b2bebba308a3'; setting = '48e6b7a6-50f5-4782-a5d4-53bb8f07e226' })
    }
    Assert-True (-not $powerCfgNoScheme.ok) 'powercfg 回滚在缺少原计划 GUID 时拒绝执行'
    Assert-True ($powerCfgNoScheme.detail -match '拒绝把原值写入当前计划') '拒绝原因说明不会写进当前计划'

    $powerCfgNoValues = & (Get-Module Executor) {
        Undo-PowerCfgOp -OpRecord ([pscustomobject]@{ before = @{ ac = $null; dc = $null; scheme = '381b4222-f694-41f0-9685-ff5bb260df2e' } }) `
            -OpDef ([pscustomobject]@{ subgroup = '2a737441-1930-4402-8d77-b2bebba308a3'; setting = '48e6b7a6-50f5-4782-a5d4-53bb8f07e226' })
    }
    Assert-True (-not $powerCfgNoValues.ok) 'powercfg 回滚在缺少 AC/DC 原值时拒绝猜测还原'

    # ---------- 3c. 计划任务回滚：失败必须点名任务 ----------
    # 此前只统计失败个数，用户无法知道是哪个任务没还原。用不存在的任务名触发失败路径，
    # 不会改动本机任何计划任务。
    $taskUndo = & (Get-Module Executor) {
        Undo-TaskOp -OpRecord ([pscustomobject]@{ before = @(@{ path = '\BwtNoSuchFolder\'; name = 'BwtNoSuchTaskXyz'; state = 'Ready' }) })
    }
    Assert-True (-not $taskUndo.ok) '计划任务回滚在启用失败时如实报失败'
    Assert-True ($taskUndo.detail -match 'BwtNoSuchTaskXyz') '计划任务回滚的失败信息点名具体任务'

    # ---------- 3d. optionalTasks：目录声明为改不了就跳过的任务 ----------
    # Windows 把部分任务的 ACL 设成管理员只有读取+执行，禁用必然失败。声明式跳过的前提是
    # **必须按权限不足判定**，而错误文本是本地化的（“拒绝访问。” / “Access is denied.”），
    # 所以按错误类别与 HRESULT 判断。
    $denied = New-Object System.Management.Automation.ErrorRecord(
        (New-Object System.UnauthorizedAccessException('denied')),
        'HRESULT 0x80070005,Disable-ScheduledTask',
        [System.Management.Automation.ErrorCategory]::PermissionDenied, $null)
    Assert-True (Test-TaskPermissionDenied -ErrorRecord $denied) '权限不足（ErrorCategory.PermissionDenied）能被识别'

    $deniedByHresult = New-Object System.Management.Automation.ErrorRecord(
        (New-Object System.Exception('x')),
        'HRESULT 0x80070005,Disable-ScheduledTask',
        [System.Management.Automation.ErrorCategory]::NotSpecified, $null)
    Assert-True (Test-TaskPermissionDenied -ErrorRecord $deniedByHresult) '只有 HRESULT 0x80070005 时也能识别'

    $other = New-Object System.Management.Automation.ErrorRecord(
        (New-Object System.Exception('boom')), 'SomeOtherError',
        [System.Management.Automation.ErrorCategory]::InvalidOperation, $null)
    Assert-True (-not (Test-TaskPermissionDenied -ErrorRecord $other)) '其它类别的错误不会被当成权限不足'

    # 跳过与否的判定规则（把策略抽成函数就是为了能这样直接验证，不需要真的造出一个受保护任务）。
    Assert-Equal 'Skip' (Resolve-TaskFailureDisposition -TaskName 'Protected' -ErrorRecord $denied -OptionalTasks @('Protected')) '已声明 + 权限不足 => 跳过'
    Assert-Equal 'Fail' (Resolve-TaskFailureDisposition -TaskName 'Protected' -ErrorRecord $denied -OptionalTasks @('Other')) '权限不足但未声明 => 仍然算失败'
    Assert-Equal 'Fail' (Resolve-TaskFailureDisposition -TaskName 'Protected' -ErrorRecord $other -OptionalTasks @('Protected')) '已声明但不是权限不足 => 仍然算失败（不掩盖真实故障）'
    Assert-Equal 'Fail' (Resolve-TaskFailureDisposition -TaskName 'Protected' -ErrorRecord $other -OptionalTasks @()) '未声明且非权限不足 => 失败'
    Assert-Equal 'Fail' (Resolve-TaskFailureDisposition -TaskName '' -ErrorRecord $denied -OptionalTasks $null) '空声明表时不会误跳'

    # 任务夹在本机不存在属于「可选对象不存在」，是既有的安全跳过语义（README 有说明），
    # 不是失败；用不存在的任务夹验证，不会改动本机任何计划任务。
    $absentFolder = & (Get-Module Executor) {
        Invoke-TaskOp -Op ([pscustomobject]@{ type = 'task'; operationId = 'T.op01'; path = '\BwtNoSuchFolder\' })
    }
    Assert-True $absentFolder.ok '任务夹不存在时按无操作跳过（安全跳过语义）'
    Assert-True ([bool]$absentFolder.skipped) '任务夹不存在时标记为跳过而不是已应用'

    # ---------- 4. 服务回滚：无快照时拒绝而不是瞎写 ----------
    $svcUndo = & (Get-Module Executor) {
        Undo-ServiceOp -OpRecord ([pscustomobject]@{ target = 'BwtNoSuchService'; before = $null })
    }
    Assert-True (-not $svcUndo.ok) '服务回滚在无快照时如实报失败（由回滚循环判定为“无需还原”）'

    # ---------- 5. AppX：全部失败不能被伪装成“跳过（成功）” ----------
    # 修复前：ok=false 但 skipped=true -> 模块级统计排除跳过的操作 -> 报 Ok/Applied，
    # 用户以为后台限制生效了，实际一个包都没改到。
    $appx = Invoke-AppxBackgroundOp -Op ([pscustomobject]@{ type = 'appxBackground' }) -PackageNames @('BwtNoSuchPackageXyz123')
    Assert-True (-not $appx.ok) '所有选中包都不存在时操作为失败'
    Assert-True (-not $appx.skipped) '所有选中包都不存在时不算“跳过”'
    Assert-True ($null -eq $appx.before) '没有任何改动时快照为 $null（否则空数组会让 hasChanges 变成 true）'

    # ---------- 6. 可写模块里的 command 操作必须声明 rollback ----------
    # 否则 Undo-CommandOp 对空 rollback 直接返回成功，回滚事务被标成“已还原”，
    # 而系统其实什么都没还原——正是本项目宣称要避免的行为。
    $commandModule = [pscustomobject]@{
        id = 'TEST-CMD'; name = 'cmd'; category = 'MNT'; risk = 'low'
        ops = @([pscustomobject]@{ type = 'command'; operationId = 'TEST-CMD.op01'; shell = 'cmd'; apply = 'ver'; rollback = '' })
    }
    $reversible = Test-ModuleReversible -Module $commandModule
    Assert-True (-not $reversible.Ok) '可写模块里没有 rollback 的 command 操作被拒绝执行'

    $commandModuleWithRollback = [pscustomobject]@{
        id = 'TEST-CMD2'; name = 'cmd2'; category = 'MNT'; risk = 'low'
        ops = @([pscustomobject]@{ type = 'command'; operationId = 'TEST-CMD2.op01'; shell = 'cmd'; apply = 'ver'; rollback = 'ver' })
    }
    Assert-True (Test-ModuleReversible -Module $commandModuleWithRollback).Ok '声明了 rollback 的 command 操作照常通过校验'

    $readOnlyCommandModule = [pscustomobject]@{
        id = 'TEST-CMD3'; name = 'cmd3'; category = 'MNT'; risk = 'low'; readOnly = $true
        ops = @([pscustomobject]@{ type = 'command'; operationId = 'TEST-CMD3.op01'; shell = 'cmd'; apply = 'ver'; rollback = '' })
    }
    Assert-True (Test-ModuleReversible -Module $readOnlyCommandModule).Ok '只读模块的 command 操作不受该限制（目录里现有 3 个都属此类）'

    # ---------- 7. 端到端：一次失败的操作不会让模块被永久锁死 ----------
    # 复现真实场景：机器上缺少某个（非 optional）服务。修复前 apply 报 RecoveryRequired，
    # 回滚因“无捕获数据”报失败，事务停在 RecoveryRequired（= 尚未还原），模块再也无法 Apply。
    New-Item -Path $regRoot -Force | Out-Null
    New-ItemProperty -Path $regRoot -Name RollbackProbe -Value 'original' -PropertyType String -Force | Out-Null

    $wedgeModule = [pscustomobject]@{
        id = 'TEST-WEDGE'; name = 'wedge'; category = 'SVC'; risk = 'low'
        ops = @(
            [pscustomobject]@{ type = 'service'; operationId = 'TEST-WEDGE.op01'; name = 'BwtNoSuchServiceXyz'; startup = 'Disabled' },
            [pscustomobject]@{ type = 'registry'; operationId = 'TEST-WEDGE.op02'; path = $regRoot; name = 'RollbackProbe'; kind = 'String'; data = 'changed' }
        )
    }

    $apply = Invoke-ModuleApply -Module $wedgeModule -OpOverrides @()
    Assert-True (-not $apply.Ok) '缺少服务时模块 Apply 如实失败'
    Assert-Equal 'changed' (Get-ItemProperty $regRoot).RollbackProbe '失败前已成功的注册表操作确实生效'
    Assert-True ($null -ne (Get-ModuleLastApply -ModuleId 'TEST-WEDGE')) '失败后模块被计为“尚未还原”（防止覆盖原始快照）'

    $rollback = Invoke-ModuleRollback -Module $wedgeModule
    Assert-True $rollback.Ok '回滚成功：无快照的操作按“无需还原”处理，而不是失败'
    Assert-Equal 'original' (Get-ItemProperty $regRoot).RollbackProbe '注册表值被精确还原'
    $noSnapshotOp = @($rollback.Results | Where-Object { $_.operationId -eq 'TEST-WEDGE.op01' })[0]
    Assert-True $noSnapshotOp.ok '无快照操作在回滚中报告成功（未写入过，无需还原）'
    Assert-True ($null -eq (Get-ModuleLastApply -ModuleId 'TEST-WEDGE')) '回滚后模块不再被锁死（可以再次 Apply）'

    $reapply = Invoke-ModuleApply -Module $wedgeModule -OpOverrides @()
    Assert-True (-not $reapply.Ok) '可以再次 Apply（本次仍因缺服务失败，但不再被账本挡住）'
    Assert-True ($reapply.Results[0].detail -notmatch '已有未回滚记录') '重复 Apply 不再被“已有未回滚记录”拒绝'
    $finalRollback = Invoke-ModuleRollback -Module $wedgeModule
    Assert-True $finalRollback.Ok '第二次回滚同样成功'
    Assert-Equal 'original' (Get-ItemProperty $regRoot).RollbackProbe '第二次回滚后注册表值仍是原值'

    # ---------- 8. 端到端：optional 且不存在的服务被跳过，不再让模块被卡死 ----------
    # 这是 SVC-01 在真机上的形态：两个 optional 服务不存在。修复前它们被记成“已应用”，
    # 回滚用空快照报失败，事务停在 RecoveryRequired，模块再也无法 Apply。
    $optionalModule = [pscustomobject]@{
        id = 'TEST-OPTIONAL'; name = 'optional'; category = 'SVC'; risk = 'low'
        ops = @(
            [pscustomobject]@{ type = 'service'; operationId = 'TEST-OPTIONAL.op01'; name = 'BwtNoSuchServiceAbc'; startup = 'Disabled'; optional = $true },
            [pscustomobject]@{ type = 'registry'; operationId = 'TEST-OPTIONAL.op02'; path = $regRoot; name = 'RollbackProbe'; kind = 'String'; data = 'optional-changed' }
        )
    }

    $optionalApply = Invoke-ModuleApply -Module $optionalModule -OpOverrides @()
    Assert-True $optionalApply.Ok 'optional 服务不存在时模块整体仍然成功'
    $skippedOp = @($optionalApply.Results | Where-Object { $_.operationId -eq 'TEST-OPTIONAL.op01' })[0]
    Assert-True ([bool]$skippedOp.skipped) '不存在的 optional 服务被标记为跳过'

    $optionalTx = Get-ModuleLastApply -ModuleId 'TEST-OPTIONAL'
    $skippedRecord = @($optionalTx.ops | Where-Object { $_.operationId -eq 'TEST-OPTIONAL.op01' })[0]
    Assert-Equal 'Skipped' $skippedRecord.status '账本里被跳过的操作记成 Skipped（而不是 Applied）'
    Assert-True ([bool]$skippedRecord.skipped) '账本里的 skipped 标记为真'

    $optionalRollback = Invoke-ModuleRollback -Module $optionalModule
    Assert-True $optionalRollback.Ok '回滚成功（被跳过的操作不会被拿去还原）'
    Assert-Equal 'original' (Get-ItemProperty $regRoot).RollbackProbe '注册表值被还原'
    Assert-True ($null -eq (Get-ModuleLastApply -ModuleId 'TEST-OPTIONAL')) '模块不再被卡死'

    # ---------- 9. 只读命令模块的命令必须真的返回成功 ----------
    # MNT-04（启动项查看）此前每次都报失败，而它的输出其实完全正确：命令用 -EA 0 探测可能不存在的
    # 键与目录，错误消息被静默、$? 却仍为 false，于是 powershell.exe -Command 以退出码 1 结束，
    # 引擎据此判定操作失败。这里直接跑目录里的真实命令，把这个行为锁住。
    # （MNT-02 是 sfc /verifyonly + DISM /ScanHealth 扫描，动辄数分钟，不适合放进单元测试，已另行真机核验。）
    $catalog = Get-Content "$root\config\modules.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($module in @($catalog.modules | Where-Object { $_.readOnly -and $_.id -ne 'MNT-02' })) {
        foreach ($op in @($module.ops | Where-Object { $_.type -eq 'command' })) {
            $result = & (Get-Module Executor) { param($o) Invoke-CommandOp -Op $o } $op
            Assert-True ([bool]$result.ok) ("只读命令模块 {0} 的命令返回成功（退出码未被无害探测污染）" -f $module.id)
        }
    }

    # ---------- 10. 动作型操作（重启资源管理器）没有可回滚的原值 ----------
    # 「重启资源管理器」不改任何配置：它结束 explorer.exe 并等系统重建 shell。因此它既没有可回滚的
    # 原值，也不该产生“需要还原”的记录——否则用户每想再重启一次，都得先做一次毫无意义的回滚。
    # 这里不真的去结束 explorer.exe（那是真机往返核验的事），只锁住判定与回滚语义。
    Assert-True (Test-OperationSnapshotMissing -Record ([pscustomobject]@{ provider='restartExplorer'; before=$null; after='已重启' }) -Provider 'restartExplorer') `
        '重启资源管理器的快照恒为缺失（它是动作，不是状态变更）'

    # 关键回归：after 里写的是这次动作的结果说明（非空字符串），不能被当成“确实改过、需要还原”的证据。
    $restartRecord = [pscustomobject]@{
        operationId = 'TEST-RESTART.op01'; provider = 'restartExplorer'; status = 'Applied'
        before = $null; after = 'explorer.exe 已重新启动（新 PID: 1234）'
    }
    Assert-True (Test-OperationNothingToUndo -Record $restartRecord -Provider 'restartExplorer') `
        '动作型操作按「没有东西需要还原」处理（after 是结果说明，不是被改成的值）'

    # 端到端：账本里一条 restartExplorer 的 Apply 记录，回滚必须成功且不谎报做了还原。
    $restartModule = [pscustomobject]@{
        id = 'TEST-RESTART'; name = 'restart'; category = 'UI'; risk = 'low'
        ops = @([pscustomobject]@{ type = 'restartExplorer'; operationId = 'TEST-RESTART.op01' })
    }
    $restartTx = Begin-JournalTransaction -ModuleId 'TEST-RESTART' -Action 'apply'
    $restartNow = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
    Commit-JournalOperation -TransactionId $restartTx.id -OperationId 'TEST-RESTART.op01' -Provider 'restartExplorer' `
        -Target 'explorer.exe' -Before $null -After 'explorer.exe 已重新启动（新 PID: 1234）' -Status 'Applied' `
        -Error '' -Detail '已结束 3 个资源管理器进程，系统已重新启动它' -StartedAt $restartNow -CompletedAt $restartNow | Out-Null
    Set-JournalTransactionState -TransactionId $restartTx.id -State 'Applied' -HasChanges $true

    $restartRollback = Invoke-TransactionRollback -Module $restartModule -SourceTransactionId $restartTx.id
    Assert-True $restartRollback.Ok '重启资源管理器的回滚如实成功（不会因为“没东西可还原”被判失败）'
    Assert-True ($restartRollback.Results[0].detail -match '没有留下需要还原的内容|没有原始状态') `
        '回滚说明如实指出该操作没有需要还原的内容'

    # 本机 Winlogon 的 AutoRestartShell 决定这条路径能不能走：为 0 时必须先拒绝执行，
    # 而不是先把进程杀掉、留下一个没有任务栏的会话。用一个临时键把这条分支真正测到。
    $restartProbeKey = 'HKCU:\Software\BaiWindowsToolsHandlerRollbackTest\Winlogon'
    New-Item -Path $restartProbeKey -Force | Out-Null
    New-ItemProperty -Path $restartProbeKey -Name AutoRestartShell -Value 0 -PropertyType DWord -Force | Out-Null
    $blocked = Test-ExplorerAutoRestartEnabled -KeyPath $restartProbeKey
    Assert-True (-not $blocked.Ok) 'AutoRestartShell=0 时拒绝执行（fail-closed，不先杀进程）'
    Assert-True ($blocked.Reason -match 'AutoRestartShell=0') '拒绝原因点名 AutoRestartShell=0'

    New-ItemProperty -Path $restartProbeKey -Name AutoRestartShell -Value 1 -PropertyType DWord -Force | Out-Null
    Assert-True (Test-ExplorerAutoRestartEnabled -KeyPath $restartProbeKey).Ok 'AutoRestartShell=1 时允许执行'

    Remove-ItemProperty -Path $restartProbeKey -Name AutoRestartShell -Force
    $missingValue = Test-ExplorerAutoRestartEnabled -KeyPath $restartProbeKey
    Assert-True $missingValue.Ok '未显式设置该值时按 Windows 默认（自动重启）放行'
    Assert-True ($missingValue.Reason -match '默认') '未设置时的说明写明按默认处理'
    Assert-True (Test-ExplorerAutoRestartEnabled).Ok '本机 Winlogon 的判定可正常读取'

    # 目录里的重启资源管理器模块必须只声明这一个动作，并且不是只读模块。
    $restartCatalogModule = @($catalog.modules | Where-Object { $_.id -eq 'UI-24' })[0]
    Assert-True ($null -ne $restartCatalogModule) '目录里存在「重启资源管理器」模块（UI-24）'
    Assert-Equal 1 @($restartCatalogModule.ops).Count '该模块只有一个操作'
    Assert-Equal 'restartExplorer' ([string]$restartCatalogModule.ops[0].type) '该模块的操作类型是 restartExplorer'
    Assert-True (-not [bool]$restartCatalogModule.readOnly) '它不是只读模块（它会真的结束进程）'

    # ---------- 11. 从文件导入电源计划：路径解析与失败关闭 ----------
    $resolved = Get-PowerPlanFilePath -File 'ryan-dedicated-amd.pow'
    Assert-True ($resolved -like '*config\powerplans\ryan-dedicated-amd.pow') '电源计划文件路径解析到 config\powerplans 下'
    Assert-True (Test-Path -LiteralPath $resolved) '该 .pow 文件确实随仓库分发'

    # 计划是否存在必须以注册表为准：powercfg /list 在本机只列出 16 个方案里的 3 个。
    Assert-True (-not (Test-PowerSchemeExists -Guid 'ffffffff-ffff-ffff-ffff-ffffffffffff')) '不存在的计划 GUID 判定为不存在'
    Assert-True (Test-PowerSchemeExists -Guid '381b4222-f694-41f0-9685-ff5bb260df2e') '系统自带「平衡」计划判定为存在（注册表为准）'
    Assert-True (-not (Test-PowerSchemeExists -Guid '')) '空 GUID 判定为不存在'

    # 文件缺失必须如实失败，且不产生任何修改。
    $missingFile = & (Get-Module Executor) {
        Invoke-PowerPlanOp -Op ([pscustomobject]@{
            type='powerplan'; target='b050bfd9-238e-4e7b-b719-1c9afbc22509'; file='bwt-no-such-plan.pow'; name='x' })
    }
    Assert-True (-not $missingFile.ok) '电源计划文件缺失时操作如实失败'
    Assert-True ($missingFile.detail -match '不存在') '失败原因说明文件不存在'
    Assert-True (-not [bool]$missingFile.before.created) '失败时没有把任何计划记成「本次创建」（否则回滚会误删）'

    # target 必须是 GUID：用别名的话回滚无法精确定位要删除的计划。
    $badTarget = & (Get-Module Executor) {
        Invoke-PowerPlanOp -Op ([pscustomobject]@{
            type='powerplan'; target='SCHEME_MIN'; file='ryan-dedicated-amd.pow'; name='x' })
    }
    Assert-True (-not $badTarget.ok) '从文件导入时 target 不是 GUID 会被拒绝'
    Assert-True ($badTarget.detail -match '固定 GUID') '拒绝原因说明 target 必须是固定 GUID'

    Write-Host "[PASS] Handler rollback tests completed: $script:Passed assertions." -ForegroundColor Green
} finally {
    Remove-Item $regRoot -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue
}
