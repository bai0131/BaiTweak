#Requires -Version 5.1
# Reversibility.Tests.ps1 - “无法回滚就不允许写入”与“回滚不得谎报成功”
#
# 背景（真实缺陷）：某台机器上的 HKLM\...\CurrentVersion\Policies\DataCollection\AllowTelemetry
# 被外部策略钉住——删除不报错但值立刻回来。旧实现把它报告为“已删除新建值”，
# 等于告诉用户已经还原，实际没有。
#
# 为了让测试自包含且不需要管理员权限，这里用 HKCU 临时键上的“拒绝 SetValue 权限”来模拟
# 删除不生效：删除注册表值需要该键的 SetValue 权限，拒绝后删除会失败而值仍然存在。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

$stateDir = Join-Path $env:TEMP ('BWT-Reversible-' + [guid]::NewGuid().ToString('N'))
$testRoot = 'HKCU:\Software\BaiWindowsToolsReversibilityTest'
New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
Remove-Item $testRoot -Recurse -Force -ErrorAction SilentlyContinue
Initialize-Journal -StateDir $stateDir -EngineVersion '2.0.0' -CatalogVersion '1.0.0'

$denyRule = $null
try {
    New-Item -Path $testRoot -Force | Out-Null

    # ---- 1) 普通值：可逆，且可逆性探针不留残留 ----
    $module = [pscustomobject]@{
        id = 'TEST-REV'; name = 'reversibility'; category = 'REG'
        ops = @([pscustomobject]@{
                type = 'registry'; operationId = 'TEST-REV.op01'
                path = $testRoot; name = 'ProbeTarget'; kind = 'DWord'; data = 7
            })
    }

    $namesBefore = @((Get-Item -Path $testRoot).GetValueNames())
    $apply = Invoke-ModuleApply -Module $module -OpOverrides @()
    Assert-True $apply.Ok '普通值应用成功'
    Assert-True ((Get-ItemProperty -Path $testRoot -Name ProbeTarget).ProbeTarget -eq 7) '目标值已写入'

    $rollback = Invoke-ModuleRollback -Module $module
    Assert-True $rollback.Ok '普通值回滚成功'
    $namesAfter = @((Get-Item -Path $testRoot).GetValueNames())
    Assert-True ($namesAfter -notcontains 'ProbeTarget') '回滚后目标值已删除'
    Assert-True ($namesAfter.Count -eq $namesBefore.Count) '可逆性探针没有留下任何残留值'

    # ---- 2) 目标键不存在时：探针造键试删除后必须把键清掉，往返也不得留下空键 ----
    # 真机往返核验抓到的缺陷：探针为了试删除会先把键造出来，却不删回去；随后 Get-RegCapture 就把
    # “键原本存在”写进快照，回滚于是不删这个键，一次完整的 Apply→Rollback 会留下一个空键
    # （核验器把它报成 pre=key=absent / post=value=absent 的 DIFF）。
    # 必须放在“拒绝 SetValue”之前：那之后本键会继承拒绝规则，探针的删除本来就会失败。
    $missingKey = 'HKCU:\Software\BaiWindowsToolsReversibilityTest\MissingKey'
    Remove-Item $missingKey -Recurse -Force -ErrorAction SilentlyContinue
    Assert-True (-not (Test-Path -LiteralPath $missingKey)) '目标键一开始不存在（前提成立）'

    $newKeyModule = [pscustomobject]@{
        id = 'TEST-NEWKEY'; name = 'newkey'; category = 'REG'
        ops = @([pscustomobject]@{
                type = 'registry'; operationId = 'TEST-NEWKEY.op01'
                path = $missingKey; name = 'FreshValue'; kind = 'DWord'; data = 1
            })
    }
    $probeOnly = Test-ModuleReversible -Module $newKeyModule
    Assert-True $probeOnly.Ok '目标键不存在时该操作仍判定为可逆'
    Assert-True (-not (Test-Path -LiteralPath $missingKey)) '可逆性探针没有把试删除用的键留下'

    $newKeyApply = Invoke-ModuleApply -Module $newKeyModule -OpOverrides @()
    Assert-True $newKeyApply.Ok '目标键不存在时应用成功'
    Assert-True ((Get-ItemProperty -Path $missingKey -Name FreshValue).FreshValue -eq 1) '值已写入新键'
    $newKeyRollback = Invoke-ModuleRollback -Module $newKeyModule
    Assert-True $newKeyRollback.Ok '回滚成功'
    Assert-True (-not (Test-Path -LiteralPath $missingKey)) '往返之后连键一起清掉（不留空键残留）'

    # ---- 3) 模拟“被钉住”：拒绝该键的 SetValue 权限后，删除注册表值会失败 ----
    New-ItemProperty -Path $testRoot -Name 'Pinned' -Value 5 -PropertyType DWord -Force | Out-Null
    Assert-True ((Get-ItemProperty -Path $testRoot -Name Pinned).Pinned -eq 5) '已创建将被钉住的值'

    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $acl = Get-Acl -Path $testRoot
    $denyRule = New-Object System.Security.AccessControl.RegistryAccessRule($identity, 'SetValue', 'Deny')
    $acl.AddAccessRule($denyRule)
    Set-Acl -Path $testRoot -AclObject $acl

    # 2a) 回滚必须报告失败，而不是谎报“已删除”
    # Undo-RegistryOp 是引擎内部步骤，这里通过模块作用域调用，避免为测试扩大公开接口。
    $pinnedRecord = @{
        type   = 'registry'
        target = "$testRoot\Pinned"
        before = @{ keyExists = $true; exists = $false; kind = $null; data = $null }
    }
    $executorModule = Get-Module Executor
    $undo = & $executorModule { param($record) Undo-RegistryOp -OpRecord $record } $pinnedRecord
    Assert-True (-not $undo.ok) '删除未生效时回滚报告失败'
    Assert-True ($undo.detail -match '无法回滚') '失败原因明确说明无法回滚'
    Assert-True (@((Get-Item -Path $testRoot).GetValueNames()) -contains 'Pinned') '值确实仍然存在（证明场景有效）'

    # 2b) 应用前的可逆性校验必须拒绝写入不可回滚的值
    $probeOp = [pscustomobject]@{ path = $testRoot; name = 'AnotherPinned'; kind = 'DWord'; data = 1 }
    $probe = Test-RegistryOpReversible -Op $probeOp
    Assert-True (-not $probe.Ok) '可逆性校验拒绝无法回滚的目标'

    $blockedModule = [pscustomobject]@{
        id = 'TEST-BLOCKED'; name = 'blocked'; category = 'REG'
        ops = @([pscustomobject]@{
                type = 'registry'; operationId = 'TEST-BLOCKED.op01'
                path = $testRoot; name = 'AnotherPinned'; kind = 'DWord'; data = 1
            })
    }
    $blockedApply = Invoke-ModuleApply -Module $blockedModule -OpOverrides @()
    Assert-True (-not $blockedApply.Ok) '无法回滚的模块被拒绝执行'
    Assert-True (@((Get-Item -Path $testRoot).GetValueNames()) -notcontains 'AnotherPinned') '被拒绝的模块没有写入任何值'

    # ---- 4) 账本：被拒绝的模块不写入系统，但拒绝本身必须可见 ----
    # 可逆性探针可能已经触碰过系统，因此拒绝必须留下记录，不能成为“未记录的变更”。
    $journal = Get-Content (Join-Path $stateDir 'journal.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $blockedTx = @($journal.transactions | Where-Object { $_.moduleId -eq 'TEST-BLOCKED' })
    Assert-True ($blockedTx.Count -eq 1) '被可逆性校验拒绝的模块留下一条账本事务（拒绝可见）'
    Assert-True ($blockedTx[0].state -in @('Failed', 'RecoveryRequired')) '该事务状态标为失败或需要恢复'
    Assert-True ($blockedTx[0].ops[0].status -eq 'Failed') '事务内记录了被拒绝的操作'
    Assert-True (-not [string]::IsNullOrWhiteSpace([string]$blockedTx[0].ops[0].error)) '事务内记录了拒绝原因'
    Assert-True (@($journal.transactions | Where-Object { $_.state -eq 'Reverted' }).Count -ge 1) '账本记录了已还原的事务'

    Write-Host '[PASS] Reversibility tests completed.' -ForegroundColor Green
} finally {
    # 清理必须稳健：拒绝 SetValue 的 ACE 会挡住普通删除，因此显式请求“更改权限”再删除。
    # 测试自身留下的半锁定键属于测试缺陷，不能留给用户处理。
    try {
        $subKeyPath = 'Software\BaiWindowsToolsReversibilityTest'
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey(
            $subKeyPath,
            [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
            [System.Security.AccessControl.RegistryRights]::ChangePermissions)
        if ($key) {
            $acl = $key.GetAccessControl([System.Security.AccessControl.AccessControlSections]::Access)
            foreach ($deny in @($acl.Access | Where-Object { $_.AccessControlType -eq 'Deny' })) {
                [void]$acl.RemoveAccessRule($deny)
            }
            $acl.SetAccessRuleProtection($true, $true)
            $key.SetAccessControl($acl)
            $key.Close()
        }
    } catch {
        Write-Warning ('移除测试用拒绝规则失败：' + $_.Exception.Message)
    }

    Remove-Item $testRoot -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $testRoot) { Write-Warning ('测试键未被清理：' + $testRoot) }
    Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue
}
