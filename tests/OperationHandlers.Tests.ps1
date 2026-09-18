#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking

$stateDir = Join-Path $env:TEMP ('BaiWindowsTools-Handlers-' + [guid]::NewGuid())
$regRoot = 'HKCU:\Software\BaiWindowsToolsHandlerTest'
New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
Remove-Item $regRoot -Recurse -Force -ErrorAction SilentlyContinue
Initialize-Journal -StateDir $stateDir

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

try {
    New-Item -Path $regRoot -Force | Out-Null
    New-ItemProperty -Path $regRoot -Name SettingsPageVisibility -Value 'hide:network' -PropertyType String -Force | Out-Null
    $appendModule = [pscustomobject]@{
        id='TEST-APPEND'; name='append'; category='REG'; ops=@([pscustomobject]@{
            operationId='TEST-APPEND.visibility'; type='registryAppend'; path=$regRoot; name='SettingsPageVisibility'; items=@('hide:aicomponents','appactions')
        })
    }
    $a1 = Invoke-ModuleApply -Module $appendModule -OpOverrides @()
    Assert-True $a1.Ok 'registryAppend Apply 成功'
    Assert-True ((Get-ItemProperty $regRoot).SettingsPageVisibility -eq 'hide:network;hide:aicomponents;appactions') 'registryAppend 保留原字符串并追加'
    $a2 = Invoke-ModuleRollback -Module $appendModule
    Assert-True $a2.Ok 'registryAppend Rollback 成功'
    Assert-True ((Get-ItemProperty $regRoot).SettingsPageVisibility -eq 'hide:network') 'registryAppend 精确恢复原字符串'

    $eachRoot = Join-Path $regRoot 'Interfaces'
    New-Item "$eachRoot\A" -Force | Out-Null
    New-Item "$eachRoot\B" -Force | Out-Null
    New-ItemProperty "$eachRoot\A" -Name TcpAckFrequency -Value 7 -PropertyType DWord -Force | Out-Null
    $eachModule = [pscustomobject]@{
        id='TEST-EACH'; name='each'; category='REG'; ops=@([pscustomobject]@{
            operationId='TEST-EACH.interfaces'; type='registryEach'; root=$eachRoot; values=@(
                [pscustomobject]@{name='TcpAckFrequency';kind='DWord';data=1},
                [pscustomobject]@{name='TCPNoDelay';kind='DWord';data=1}
            )
        })
    }
    $e1 = Invoke-ModuleApply -Module $eachModule -OpOverrides @()
    Assert-True $e1.Ok 'registryEach Apply 成功'
    Assert-True ((Get-ItemProperty "$eachRoot\A").TcpAckFrequency -eq 1) 'registryEach 修改已有值'
    Assert-True ((Get-ItemProperty "$eachRoot\B").TCPNoDelay -eq 1) 'registryEach 创建缺失值'
    $e2 = Invoke-ModuleRollback -Module $eachModule
    Assert-True $e2.Ok 'registryEach Rollback 成功'
    Assert-True ((Get-ItemProperty "$eachRoot\A").TcpAckFrequency -eq 7) 'registryEach 恢复已有原值'
    Assert-True ($null -eq (Get-ItemProperty "$eachRoot\B" -Name TCPNoDelay -ErrorAction SilentlyContinue).TCPNoDelay) 'registryEach 删除原本不存在的值'

    # ---------- 注册表默认值（目录里写作 (default)）----------
    # Win11 经典右键菜单就是靠它：给 CLSID\{86ca1aa0-…}\InprocServer32 写一个空的 REG_SZ 默认值。
    # provider 对 (default) 只支持一半——New-ItemProperty -Name '(default)' 能写，
    # Remove-ItemProperty -Name '(default)' 却报“不存在属性”，所以读取与删除走 .NET 的值名映射。
    $defaultRoot = Join-Path $regRoot 'DefaultValueCase'
    Remove-Item $defaultRoot -Recurse -Force -ErrorAction SilentlyContinue
    $defaultModule = [pscustomobject]@{
        id='TEST-DEFAULT'; name='default'; category='REG'; ops=@([pscustomobject]@{
                operationId='TEST-DEFAULT.op01'; type='registry'
                path="$defaultRoot\InprocServer32"; name='(default)'; kind='String'; data=''
                rollbackRemoveKey=$defaultRoot
            })
    }
    $d1 = Invoke-ModuleApply -Module $defaultModule -OpOverrides @()
    Assert-True $d1.Ok '写注册表默认值的操作应用成功'
    $written = Get-Item -LiteralPath "$defaultRoot\InprocServer32"
    Assert-True (@($written.GetValueNames()) -contains '') '确实写成了默认值（无名的值）'
    Assert-True ('' -eq [string]$written.GetValue('')) '默认值是空字符串'
    Assert-True ([string]$written.GetValueKind('') -eq 'String') '默认值类型是 String（REG_SZ）'
    Assert-True ($null -ne (Get-ModuleLastApply -ModuleId 'TEST-DEFAULT')) '默认值操作进入了待回滚账本'

    $d2 = Invoke-ModuleRollback -Module $defaultModule
    Assert-True $d2.Ok '默认值回滚成功（默认值删得掉，不谎报）'
    Assert-True (-not (Test-Path -LiteralPath "$defaultRoot\InprocServer32")) '回滚删掉了新建的键'
    Assert-True (-not (Test-Path -LiteralPath $defaultRoot)) '回滚把本次新建的外层键也删掉了（rollbackRemoveKey）'
    Assert-True ($null -eq (Get-ModuleLastApply -ModuleId 'TEST-DEFAULT')) '回滚后不留未还原记录'

    # 默认值原本就存在时，回滚必须写回原值（而不是删掉它）
    New-Item -Path "$defaultRoot\InprocServer32" -Force | Out-Null
    New-ItemProperty -Path "$defaultRoot\InprocServer32" -Name '(default)' -Value 'original' -PropertyType String -Force | Out-Null
    $existingDefaultModule = [pscustomobject]@{
        id='TEST-DEFAULT2'; name='default2'; category='REG'; ops=@([pscustomobject]@{
                operationId='TEST-DEFAULT2.op01'; type='registry'
                path="$defaultRoot\InprocServer32"; name='(default)'; kind='String'; data='replaced'
                rollbackRemoveKey=$defaultRoot
            })
    }
    $d3 = Invoke-ModuleApply -Module $existingDefaultModule -OpOverrides @()
    Assert-True $d3.Ok '默认值已存在时应用成功'
    Assert-True ([string](Get-Item -LiteralPath "$defaultRoot\InprocServer32").GetValue('') -eq 'replaced') '默认值已被改写'
    $d4 = Invoke-ModuleRollback -Module $existingDefaultModule
    Assert-True $d4.Ok '默认值已存在时回滚成功'
    Assert-True ([string](Get-Item -LiteralPath "$defaultRoot\InprocServer32").GetValue('') -eq 'original') '默认值被写回原值'
    Assert-True (Test-Path -LiteralPath $defaultRoot) '原本就存在的键不会被 rollbackRemoveKey 删掉'

    # 清理键原本存在、但本次确实新建了子键时：子键照常清掉，外层键不动
    $cleanupKept = [pscustomobject]@{
        id='TEST-KEEPCLEAN'; name='keepclean'; category='REG'; ops=@([pscustomobject]@{
                operationId='TEST-KEEPCLEAN.op01'; type='registry'
                path="$defaultRoot\Child"; name='X'; kind='DWord'; data=1
                rollbackRemoveKey=$defaultRoot
            })
    }
    $k1 = Invoke-ModuleApply -Module $cleanupKept -OpOverrides @()
    Assert-True $k1.Ok '清理键原本存在时应用成功'
    $k2 = Invoke-ModuleRollback -Module $cleanupKept
    Assert-True $k2.Ok '清理键原本存在时回滚成功'
    Assert-True (Test-Path -LiteralPath $defaultRoot) '清理键原本存在 → 回滚不删除它'
    Assert-True (-not (Test-Path -LiteralPath "$defaultRoot\Child")) '本次新建的子键照常被清掉'

    $locked = [pscustomobject]@{id='TEST-LOCK';name='locked';category='MNT';locked=$true;ops=@([pscustomobject]@{type='locked';name='delete'})}
    $l = Invoke-ModuleApply -Module $locked -OpOverrides @()
    Assert-True (-not $l.Ok) '核心引擎拒绝锁定模块'
    Assert-True ($null -eq (Get-ModuleLastApply -ModuleId $locked.id)) '锁定模块不写入待回滚账本'

    $readOnly = [pscustomobject]@{id='TEST-READ';name='read';category='MNT';readOnly=$true;ops=@([pscustomobject]@{type='command';shell='cmd';apply='ver';rollback=''})}
    $ro = Invoke-ModuleApply -Module $readOnly -OpOverrides @()
    Assert-True $ro.Ok '只读命令执行成功'
    Assert-True ($null -eq (Get-ModuleLastApply -ModuleId $readOnly.id)) '只读命令不进入待回滚状态'

    # ---- 交互式取值（registry + interactive + 选项覆盖）----
    # 目录里声明 interactive 的注册表操作，可以由界面传一个值覆盖目录里的 data
    # （例如 Win32PrioritySeparation 的 13 个候选值）。两条必须守住的性质：
    #   * 非交互操作**无视**选项 —— 否则任何操作都能被外部传参改写目标值；
    #   * 选项非法（非整数/越界）时明确拒绝，而不是让 New-ItemProperty 抛难懂的错。
    $choiceOp = [pscustomobject]@{ operationId='TEST-CHOICE.op'; type='registry'; interactive=$true
        path=$regRoot; name='ChoiceValue'; kind='DWord'; data=38 }
    $choiceModule = [pscustomobject]@{ id='TEST-CHOICE'; name='choice'; category='REG'; ops=@($choiceOp) }

    $c1 = Invoke-ModuleApply -Module $choiceModule -OpOverrides @{ 'TEST-CHOICE.op' = @{ data = 42 } }
    Assert-True $c1.Ok '交互式取值：带选项时应用成功'
    Assert-True ((Get-ItemProperty -Path $regRoot -Name 'ChoiceValue').ChoiceValue -eq 42) `
        '写入的是选项给出的 42，而不是目录里的默认值 38'
    $c2 = Invoke-ModuleRollback -Module $choiceModule
    Assert-True $c2.Ok '交互式取值：回滚成功'
    Assert-True ($null -eq (Get-ItemProperty -Path $regRoot -Name 'ChoiceValue' -ErrorAction SilentlyContinue)) `
        '回滚后该值被删除（原本不存在）—— 快照取的是真实原值，与选项无关'

    # 选项非法：越界与非数字都必须拒绝
    foreach ($badValue in @(-1, 4294967296, 'abc')) {
        $bad = Invoke-ModuleApply -Module $choiceModule -OpOverrides @{ 'TEST-CHOICE.op' = @{ data = $badValue } }
        Assert-True (-not $bad.Ok) ("非法选项被拒绝: " + $badValue)
    }
    $stillAbsent = $null -eq (Get-ItemProperty -Path $regRoot -Name 'ChoiceValue' -ErrorAction SilentlyContinue)
    Assert-True $stillAbsent '被拒绝的选项没有留下任何写入痕迹'

    # 非交互操作即使收到同名选项也必须忽略它（这是「目录即真相」的底线）
    $plainOp = [pscustomobject]@{ operationId='TEST-PLAIN.op'; type='registry'
        path=$regRoot; name='PlainValue'; kind='DWord'; data=7 }
    $plainModule = [pscustomobject]@{ id='TEST-PLAIN'; name='plain'; category='REG'; ops=@($plainOp) }
    $p1 = Invoke-ModuleApply -Module $plainModule -OpOverrides @{ 'TEST-PLAIN.op' = @{ data = 999 } }
    Assert-True $p1.Ok '非交互操作带选项时仍正常执行'
    Assert-True ((Get-ItemProperty -Path $regRoot -Name 'PlainValue').PlainValue -eq 7) `
        '非交互操作忽略了选项，写入的仍是目录里的 7'
    $null = Invoke-ModuleRollback -Module $plainModule

    Write-Host '[PASS] Operation handler tests completed.' -ForegroundColor Green
} finally {
    Remove-Item $regRoot -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue
}
