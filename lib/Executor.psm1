# Executor.psm1 - 执行引擎：Apply 前自动捕获原始状态写入账本，Rollback 按账本精确还原。
# 操作类型以 lib/Modules.psm1 的 $script:SupportedOperationTypes 为准（与 modules.schema.json
# 的 operation.oneOf 一一对应）：registry / registryAppend / registryEach / service / task /
# command / fsutil / powercfg / powerplan / restorePoint / restartExplorer / dns /
# appxBackground / locked。
# 其中 restorePoint 与 restartExplorer 是「动作」型：没有可回滚的原值，见 $script:ActionOperationTypes。

# ============ 注册表 ============

# 注册表的「默认值」（regedit 里显示为 (默认)）在 .NET / GetValueNames 层面名字是空字符串。
# 目录里统一写作 (default)。PowerShell 的注册表 provider 对这个伪名只支持一半，实测（Windows
# PowerShell 5.1，本机 Win11 26200）：
#   New-ItemProperty -Name '(default)'     能写默认值（写出来确实是无名值，kind 也对）
#   Get-ItemProperty -Name '(default)'     能读回来（返回对象上有个 (default) 属性）
#   Remove-ItemProperty -Name '(default)'  报“不存在属性 (default)”——删不掉
# 所以写入沿用 provider 的写法，读取与删除按下表映射后再走 .NET API。
$script:RegDefaultValueName = '(default)'

function ConvertTo-RegValueApiName {
    # 目录里的值名 → Registry 值名（默认值即空字符串）。其余名字原样返回。
    param([AllowEmptyString()][string]$Name)
    if ($Name -eq $script:RegDefaultValueName) { return '' }
    return $Name
}

function Open-RegKeyWritable {
    <#
    .SYNOPSIS
        以可写方式打开注册表键，供只能走 .NET API 的操作（删除默认值）使用。
    .NOTES
        Get-Item 返回的键对象是**只读**打开的，在它上面 SetValue/DeleteValue 会抛
        “无法写入到注册表项”。必须自己 OpenSubKey(..., $true)。读不到时返回 $null，由调用方如实报错。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)

    if ($Path -like 'HKCU:\*') { $hive = [Microsoft.Win32.Registry]::CurrentUser; $sub = $Path.Substring(6) }
    elseif ($Path -like 'HKLM:\*') { $hive = [Microsoft.Win32.Registry]::LocalMachine; $sub = $Path.Substring(6) }
    else { return $null }

    try { return $hive.OpenSubKey($sub.TrimStart('\'), $true) } catch { return $null }
}

function Remove-RegValue {
    <#
    .SYNOPSIS
        删除注册表值；默认值走 .NET API（Remove-ItemProperty 删不掉它）。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][AllowEmptyString()][string]$Name)

    if ($Name -ne $script:RegDefaultValueName) {
        Remove-ItemProperty -Path $Path -Name $Name -ErrorAction SilentlyContinue
        return
    }

    $key = Open-RegKeyWritable -Path $Path
    if ($null -eq $key) { throw "无法以可写方式打开注册表键 $Path，无法删除默认值" }
    try { $key.DeleteValue('', $false) } finally { $key.Close() }
}

function Remove-RegCleanupKey {
    <#
    .SYNOPSIS
        回滚时删除「本次操作新建、只为此功能存在」的键（目录用 rollbackRemoveKey 声明）。
    .DESCRIPTION
        只有当该键在 Apply 之前**不存在**时才动手：键原本就存在，说明里面还有别的东西，绝不动它。
        快照里没有这个字段（老记录、或目录没声明）时什么都不做。
    #>
    [CmdletBinding()]
    param($Before)

    $key = [string](Get-OperationResultProperty -Result $Before -Name 'rollbackRemoveKey' -Default '')
    if ([string]::IsNullOrWhiteSpace($key)) { return @{ ok = $true; detail = '' } }
    if ([bool](Get-OperationResultProperty -Result $Before -Name 'rollbackRemoveKeyExists' -Default $false)) {
        # 应用前就存在 → 不是本次新建的，不动它。
        return @{ ok = $true; detail = '' }
    }

    Remove-Item -LiteralPath $key -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $key) {
        return @{ ok = $false; detail = "键 $key 是本次操作新建的，但回滚时未能删除（可能被权限或子键挡住）" }
    }
    return @{ ok = $true; detail = "已删除本次操作新建的键 $key" }
}

function Get-RegCapture {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][AllowEmptyString()][string]$Name)
    $apiName = ConvertTo-RegValueApiName -Name $Name
    try {
        $key = Get-Item -Path $Path -ErrorAction Stop
    } catch [System.Management.Automation.ItemNotFoundException] {
        return @{ keyExists = $false; exists = $false; kind = $null; data = $null }
    } catch {
        throw "无法读取注册表键 $Path，拒绝在没有快照的情况下修改: $($_.Exception.Message)"
    }
    try {
        $valueNames = @($key.GetValueNames())
        if ($valueNames -notcontains $apiName) {
            return @{ keyExists = $true; exists = $false; kind = $null; data = $null }
        }
        $val = $key.GetValue($apiName, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $kind = $key.GetValueKind($apiName)
        return @{ keyExists = $true; exists = $true; kind = [string]$kind; data = $val }
    } catch {
        throw "无法捕获注册表值 $Path\$Name，拒绝修改: $($_.Exception.Message)"
    }
}

function Invoke-RegistryOp {
    <#
    .SYNOPSIS
        写入一个注册表值；交互式操作可以由界面传一个值覆盖目录里的 data。
    .DESCRIPTION
        $Override 是「多选一」这类交互式操作的通路（例如 Win32PrioritySeparation 的 13 个候选值）。
        两条硬约束：

          1. **只有目录里声明了 interactive 的操作才接受覆盖。** 否则任何操作都能被外部传参改写
             目标值，那等于绕过了「目录即真相」这个前提。
          2. 覆盖的值必须是 0..4294967295 的整数（DWord 范围），否则直接拒绝而不是让
             New-ItemProperty 抛一个难懂的错。

        快照仍来自真实原值（$before），所以交互式取值写进去之后**回滚行为与普通 registry 操作完全一致**。
        没有 override 时这段逻辑一行都不影响原有语义。
    #>
    param([Parameter(Mandatory)]$Op, $Override)
    $before = $null
    try {
        $before = Get-RegCapture -Path $Op.path -Name $Op.name
        # 目录可以声明 rollbackRemoveKey（本次操作新建、只为此功能存在的键，例如经典右键菜单用的
        # CLSID 键）：回滚时若它原本不存在就整个删掉。把“原本在不在”记进快照，回滚才不需要目录。
        $cleanupKey = [string]$Op.rollbackRemoveKey
        if (-not [string]::IsNullOrWhiteSpace($cleanupKey)) {
            $before.rollbackRemoveKey = $cleanupKey
            $before.rollbackRemoveKeyExists = [bool](Test-Path -LiteralPath $cleanupKey)
        }
        if (-not (Test-Path $Op.path)) { New-Item -Path $Op.path -Force | Out-Null }
        $kindMap = @{ DWord = 'DWord'; String = 'String'; ExpandString = 'ExpandString'; QWord = 'QWord'; Binary = 'Binary' }
        $kind = if ($Op.kind -and $kindMap.ContainsKey($Op.kind)) { $Op.kind } else { 'DWord' }

        # 交互式取值：只有声明了 interactive 的操作才接受覆盖（见函数头注释）。
        $writeValue = $Op.data
        if ($Op.interactive -and $Override -and $null -ne $Override.data) {
            $parsed = 0L
            $raw = [string]$Override.data
            if (-not [int64]::TryParse($raw, [ref]$parsed) -or $parsed -lt 0 -or $parsed -gt 4294967295) {
                throw "交互式取值必须是 0..4294967295 之间的整数，实际收到 '$raw'"
            }
            $writeValue = $parsed
        }

        New-ItemProperty -Path $Op.path -Name $Op.name -Value $writeValue -PropertyType $kind -Force | Out-Null
        return @{ ok = $true; type = 'registry'; target = "$($Op.path)\$($Op.name)"; before = $before; after = "$writeValue"; detail = '' }
    } catch {
        return @{ ok = $false; type = 'registry'; target = "$($Op.path)\$($Op.name)"; before = $before; after = $null; detail = $_.Exception.Message }
    }
}

function Undo-RegistryOp {
    param([Parameter(Mandatory)]$OpRecord)
    $before = $OpRecord.before
    if ($null -eq $before) { return @{ ok = $false; detail = '无捕获数据，跳过' } }
    try {
        if ($before.exists) {
            $idx = $OpRecord.target.LastIndexOf('\')
            $parent = $OpRecord.target.Substring(0, $idx)
            $name = $OpRecord.target.Substring($idx + 1)

            # 这里判断的必须是**键**路径，不能是“键\值名”。注册表 provider 里值不是“项”，
            # `Test-Path <键>\<值名>` 恒为 $false——照那个判断走，就会对已经存在的键执行
            # `New-Item -Force`；而对 Explorer\Advanced 这类 ACL/属主受系统保护的键，
            # New-Item -Force 会发出一个**非终止**的 UnauthorizedAccessException（键本身毫发无损）。
            # 引擎的 $ErrorActionPreference='Stop' 会把它升级成终止错误，于是回滚报
            # “尝试执行未经授权的操作”并把事务卡在 RecoveryRequired。真机往返核验抓到的就是这个：
            # Apply 成功、回滚失败，而目标值其实一个都没错。
            if (-not (Test-Path -LiteralPath $parent)) { New-Item -Path $parent -Force | Out-Null }

            # 幂等：当前值已经与原始值完全一致时不必再写一次。这不只是省一次写入——有些值被系统
            # 保护，第三方进程根本写不进去（实测本机 Win11 的 Explorer\Advanced\TaskbarDa 就是
            # 这样：New-ItemProperty / Set-ItemProperty / reg.exe / .NET SetValue 全部被拒，
            # 而同一个键里的其他 41 个值都正常）。而“当前值已经等于原始值”恰恰说明没有东西需要
            # 还原，此时若硬写一遍就会报失败，把模块永久卡在 RecoveryRequired。
            # 读不到当前值时按老路径继续尝试写入（不因为读失败而跳过还原）。
            $current = $null
            try { $current = Get-RegCapture -Path $parent -Name $name } catch { $current = $null }
            if ($null -ne $current -and $current.exists -and
                [string]$current.kind -eq [string]$before.kind -and
                "$($current.data)" -eq "$($before.data)") {
                return @{ ok = $true; detail = "当前值已与原始值一致（$($before.data)），无需写入" }
            }

            New-ItemProperty -Path $parent -Name $name -Value $before.data -PropertyType $before.kind -Force | Out-Null
            $cleanup = Remove-RegCleanupKey -Before $before
            if (-not $cleanup.ok) { return @{ ok = $false; detail = $cleanup.detail } }
            $suffix = if ([string]::IsNullOrWhiteSpace([string]$cleanup.detail)) { '' } else { "；$($cleanup.detail)" }
            return @{ ok = $true; detail = "恢复原值: $($before.data)$suffix" }
        } else {
            $parent = $OpRecord.target -replace '\\[^\\]+$',''
            $name = $OpRecord.target -replace '^.*\\',''
            if (Test-Path $parent) {
                Remove-RegValue -Path $parent -Name $name

                # 删除必须验证：某些策略值会被外部组件（策略引擎或优化代理）立即写回，
                # 删除不会抛错但也不生效。此处若不核对，就会把“没还原”报告成“已还原”。
                $apiName = ConvertTo-RegValueApiName -Name $name
                $stillThere = if ($apiName -eq '') {
                    (Get-Item -Path $parent -ErrorAction SilentlyContinue) | ForEach-Object { $_.GetValue('') }
                } else {
                    (Get-ItemProperty -Path $parent -Name $apiName -ErrorAction SilentlyContinue).$apiName
                }
                $valueNames = @((Get-Item -Path $parent -ErrorAction SilentlyContinue).GetValueNames())
                if ($valueNames -contains $apiName) {
                    return @{
                        ok = $false
                        detail = "删除后该值仍然存在（当前值: $stillThere），可能被外部策略或优化程序钉住，无法回滚"
                    }
                }

                if ($null -ne $before.keyExists -and -not [bool]$before.keyExists) {
                    $key = Get-Item -Path $parent -ErrorAction SilentlyContinue
                    if ($key -and @($key.GetValueNames()).Count -eq 0 -and @($key.GetSubKeyNames()).Count -eq 0) {
                        Remove-Item -Path $parent -Force -ErrorAction SilentlyContinue
                    }
                }
            }
            $cleanup = Remove-RegCleanupKey -Before $before
            if (-not $cleanup.ok) { return @{ ok = $false; detail = $cleanup.detail } }
            $suffix = if ([string]::IsNullOrWhiteSpace([string]$cleanup.detail)) { '' } else { "；$($cleanup.detail)" }
            return @{ ok = $true; detail = "原值不存在，已删除新建值$suffix" }
        }
    } catch {
        return @{ ok = $false; detail = $_.Exception.Message }
    }
}

# ============ 动态注册表操作 ============

function Invoke-RegistryAppendOp {
    param([Parameter(Mandatory)]$Op)
    $before = $null
    try {
        $before = Get-RegCapture -Path $Op.path -Name $Op.name
        $current = if ($before.exists) { [string]$before.data } else { '' }
        $segments = @($current.Split(';', [System.StringSplitOptions]::RemoveEmptyEntries))
        foreach ($item in @($Op.items)) {
            if ($segments -notcontains $item) { $segments += $item }
        }
        $newValue = $segments -join ';'
        if (-not (Test-Path $Op.path)) { New-Item -Path $Op.path -Force | Out-Null }
        New-ItemProperty -Path $Op.path -Name $Op.name -Value $newValue -PropertyType String -Force | Out-Null
        return @{ ok=$true; type='registryAppend'; target="$($Op.path)\$($Op.name)"; before=$before; after=$newValue; detail="追加: $(@($Op.items) -join ', ')" }
    } catch {
        return @{ ok=$false; type='registryAppend'; target="$($Op.path)\$($Op.name)"; before=$before; after=$null; detail=$_.Exception.Message }
    }
}

function Invoke-RegistryEachOp {
    param([Parameter(Mandatory)]$Op)
    $captured = @()
    try {
        $keys = @(Get-ChildItem -Path $Op.root -ErrorAction Stop)
        foreach ($key in $keys) {
            $itemCapture = @{ path=$key.PSPath; values=@() }
            foreach ($value in @($Op.values)) {
                $itemCapture.values += @{ name=$value.name; capture=(Get-RegCapture -Path $key.PSPath -Name $value.name) }
            }
            $captured += $itemCapture
        }
        foreach ($item in $captured) {
            foreach ($value in @($Op.values)) {
                New-ItemProperty -Path $item.path -Name $value.name -Value $value.data -PropertyType $value.kind -Force | Out-Null
            }
        }
        return @{ ok=$true; type='registryEach'; target=$Op.root; before=$captured; after=$Op.values; detail="已更新 $($captured.Count) 个子键" }
    } catch {
        return @{ ok=$false; type='registryEach'; target=$Op.root; before=$captured; after=$null; detail=$_.Exception.Message }
    }
}

function Undo-RegistryEachOp {
    param([Parameter(Mandatory)]$OpRecord)
    $okCount = 0; $failCount = 0
    foreach ($item in @($OpRecord.before)) {
        foreach ($value in @($item.values)) {
            $record = @{ target="$($item.path)\$($value.name)"; before=$value.capture }
            $result = Undo-RegistryOp -OpRecord $record
            if ($result.ok) { $okCount++ } else { $failCount++ }
        }
    }
    return @{ ok=($failCount -eq 0); detail="恢复 $okCount 个值，失败 $failCount" }
}

function Test-RegistryOpReversible {
    <#
    .SYNOPSIS
        判断某个注册表操作在应用之后是否真的能回滚。
    .DESCRIPTION
        当目标值当前不存在时，回滚意味着“删除该值”。某些键值会被外部策略引擎或优化代理钉住：
        删除不会报错，但值会立刻回来。此时应用是不可逆的，必须在写入之前就拒绝，而不是等到
        用户要求回滚时才发现。

        验证方法就是真实做一次：写入目标值，删除，再确认确实不存在。
    .NOTES
        探针使用目标值本身（名称与数据都一致），因此即使删除失败留下的也是用户想要的状态，
        不会引入额外残留值。若目标键本来不存在，探针会把它造出来试删除，并在成功之后把空键删回去，
        保证探针本身不改变系统状态（否则快照会误记“键原本存在”，回滚就不会清理它）。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Op)

    $capture = Get-RegCapture -Path $Op.path -Name $Op.name
    if ($capture.exists) {
        # 值已存在，回滚是“写回原值”，不依赖删除权限。
        return @{ Ok = $true; Reason = ''; Capture = $capture }
    }

    try {
        $keyExisted = Test-Path -LiteralPath $Op.path
        $cleanupKey = [string]$Op.rollbackRemoveKey
        $cleanupKeyExisted = $true
        if (-not [string]::IsNullOrWhiteSpace($cleanupKey)) {
            $cleanupKeyExisted = [bool](Test-Path -LiteralPath $cleanupKey)
        }
        if (-not $keyExisted) { New-Item -Path $Op.path -Force | Out-Null }
        $kindMap = @{ DWord = 'DWord'; String = 'String'; ExpandString = 'ExpandString'; QWord = 'QWord'; Binary = 'Binary' }
        $kind = if ($Op.kind -and $kindMap.ContainsKey($Op.kind)) { $Op.kind } else { 'DWord' }
        New-ItemProperty -Path $Op.path -Name $Op.name -Value $Op.data -PropertyType $kind -Force | Out-Null
        Remove-RegValue -Path $Op.path -Name $Op.name

        $apiName = ConvertTo-RegValueApiName -Name $Op.name
        $valueNames = @((Get-Item -Path $Op.path -ErrorAction SilentlyContinue).GetValueNames())
        if ($valueNames -contains $apiName) {
            $current = if ($apiName -eq '') {
                (Get-Item -Path $Op.path -ErrorAction SilentlyContinue) | ForEach-Object { $_.GetValue('') }
            } else {
                (Get-ItemProperty -Path $Op.path -Name $apiName -ErrorAction SilentlyContinue).$apiName
            }
            return @{
                Ok = $false
                Reason = "目标值 $($Op.path)\$($Op.name) 一经写入便无法删除（删除后被外部策略立即写回，当前值 $current），因此无法保证可回滚。已拒绝对该模块执行任何写入。"
                Capture = $capture
                Leftover = [string]$current
            }
        }

        # 探针刚才是为了试删除才把这个键造出来的，必须还原掉。否则它的存在会被随后的
        # Get-RegCapture 当成“原本就有这个键”写进快照，回滚于是不再删除该键，一次完整的
        # Apply→Rollback 就会留下一个空键（真机往返核验就是这样把它报成 DIFF 的）。
        if (-not $keyExisted) {
            $key = Get-Item -Path $Op.path -ErrorAction SilentlyContinue
            if ($key -and @($key.GetValueNames()).Count -eq 0 -and @($key.GetSubKeyNames()).Count -eq 0) {
                Remove-Item -Path $Op.path -Force -ErrorAction SilentlyContinue
            }
        }

        # 声明了 rollbackRemoveKey 且原本不存在时，回滚会把整个键删掉；这里同样先把探针造出来的
        # 那部分清掉，并如实验证删得掉——删不掉就不能谎称可回滚。
        if (-not [string]::IsNullOrWhiteSpace($cleanupKey) -and -not $cleanupKeyExisted) {
            Remove-Item -LiteralPath $cleanupKey -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $cleanupKey) {
                return @{
                    Ok = $false
                    Reason = "回滚需要删除本次新建的键 $cleanupKey，但探针无法把它删除（可能被权限或子键挡住），因此无法保证可回滚。已拒绝对该模块执行任何写入。"
                    Capture = $capture
                    Leftover = $cleanupKey
                }
            }
        }

        return @{ Ok = $true; Reason = ''; Capture = $capture }
    } catch {
        return @{ Ok = $false; Reason = "无法验证注册表操作的可逆性：$($_.Exception.Message)"; Capture = $capture }
    }
}

function Test-ModuleReversible {
    <#
    .SYNOPSIS
        在应用任何变更之前，验证整个模块的注册表操作都能回滚。
    .DESCRIPTION
        失败即关闭：只要有任意一个操作无法回滚，就不执行该模块的任何写入，
        避免出现“应用了一部分、却无法还原”的状态。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Module)

    if ($Module.readOnly) { return @{ Ok = $true; Reason = ''; FailedOp = $null; Capture = $null } }

    foreach ($op in @($Module.ops)) {
        switch ($op.type) {
            'registry' {
                $result = Test-RegistryOpReversible -Op $op
                if (-not $result.Ok) {
                    return @{ Ok = $false; Reason = $result.Reason; FailedOp = $op; Capture = $result.Capture; Leftover = $result.Leftover }
                }
            }
            'registryAppend' {
                # 追加操作只有在原值不存在时才需要删除；探针不写入内容，仅验证可删除性。
                $capture = Get-RegCapture -Path $op.path -Name $op.name
                if (-not $capture.exists) {
                    $probe = [pscustomobject]@{ path = $op.path; name = $op.name; kind = 'String'; data = '' }
                    $result = Test-RegistryOpReversible -Op $probe
                    if (-not $result.Ok) {
                        return @{ Ok = $false; Reason = $result.Reason; FailedOp = $op; Capture = $capture; Leftover = $result.Leftover }
                    }
                }
            }
            'command' {
                # 可写模块里的命令操作必须声明 rollback。否则 Undo-CommandOp 对空 rollback 直接返回成功，
                # 一次“改了什么、但没记录、也无法还原”的命令会被标成已还原——这正是本项目声称要避免的。
                # 目录里现有 3 个 command 操作都在只读模块中（readOnly 在上面已提前返回），不受影响。
                if ([string]::IsNullOrEmpty([string]$op.rollback)) {
                    return @{
                        Ok = $false
                        Reason = "操作 $($op.operationId) 是 command 类型但没有声明 rollback 命令，应用后无法还原。已拒绝对该模块执行任何写入。"
                        FailedOp = $op
                        Capture = $null
                        Leftover = $null
                    }
                }
            }
            default { }
        }
    }

    return @{ Ok = $true; Reason = ''; FailedOp = $null; Capture = $null }
}

# ============ 服务 ============

function Invoke-ServiceOp {
    param([Parameter(Mandatory)]$Op)
    $svc = Get-Service -Name $Op.name -ErrorAction SilentlyContinue
    if (-not $svc) {
        if ($Op.optional) { return @{ ok = $true; type='service'; target=$Op.name; before=$null; after=$null; detail='服务不存在，已跳过(optional)'; skipped=$true } }
        return @{ ok = $false; type='service'; target=$Op.name; before=$null; after=$null; detail='服务不存在' }
    }
    $startVal = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$($Op.name)" -Name Start -ErrorAction SilentlyContinue).Start
    $before = @{ start = $startVal; running = ($svc.Status -eq 'Running') }
    try {
        $svcObj = Get-Service -Name $Op.name
        if ($Op.stop -and $svcObj.Status -eq 'Running') {
            Stop-Service -Name $Op.name -Force -ErrorAction SilentlyContinue
        }
        Set-Service -Name $Op.name -StartupType $Op.startup -ErrorAction Stop
        return @{ ok = $true; type='service'; target=$Op.name; before=$before; after=$Op.startup; detail="启动类型 -> $($Op.startup)" }
    } catch {
        # Set-Service 对部分驱动类服务会失败，回退直写注册表 Start
        try {
            $map = @{ Disabled = 4; Manual = 3; Automatic = 2 }
            Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$($Op.name)" -Name Start -Value $map[$Op.startup] -Type DWord
            return @{ ok = $true; type='service'; target=$Op.name; before=$before; after=$Op.startup; detail="启动类型 -> $($Op.startup) (注册表直写)" }
        } catch {
            return @{ ok = $false; type='service'; target=$Op.name; before=$before; after=$null; detail=$_.Exception.Message }
        }
    }
}

function Undo-ServiceOp {
    param([Parameter(Mandatory)]$OpRecord)
    $before = $OpRecord.before
    if ($null -eq $before -or $null -eq $before.start) { return @{ ok = $false; detail = '无捕获数据，跳过' } }
    $name = $OpRecord.target
    $servicePath = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
    $targetStart = [int]$before.start
    try {
        # 优先经服务控制管理器恢复（与 Apply 方向对称）。直写注册表会绕过 SCM：SCM 仍缓存着
        # Apply 写入的值（例如 Disabled），随后 Start-Service 就会以“无法启动服务”失败——
        # 实测 Spooler 正是如此，结果服务保持停止，只有重启系统才恢复运行。
        $startupMap = @{ 2 = 'Automatic'; 3 = 'Manual'; 4 = 'Disabled' }
        $restored = $false
        if ($startupMap.ContainsKey($targetStart)) {
            try {
                Set-Service -Name $name -StartupType $startupMap[$targetStart] -ErrorAction Stop
                $restored = $true
            } catch {
                $restored = $false
            }
        }
        if (-not $restored) {
            # 驱动类服务以及 Start=0/1（boot/system）无法用 Set-Service 表达，回退直写注册表。
            Set-ItemProperty -Path $servicePath -Name Start -Value $targetStart -Type DWord -ErrorAction Stop
        }

        # 写回后必须读回核对：写入可能被拒绝或被外部策略改写，不核对就会把没还原报告成已还原。
        $actual = (Get-ItemProperty -Path $servicePath -Name Start -ErrorAction SilentlyContinue).Start
        if ($null -eq $actual -or [int]$actual -ne $targetStart) {
            return @{ ok = $false; detail = "恢复启动类型失败：写入后读回为 $(if ($null -eq $actual) { '不存在' } else { $actual })，期望 $targetStart" }
        }

        if ($before.running) {
            $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
            if ($svc -and $svc.Status -ne 'Running') {
                # 配置已经还原成功，重启失败属于“运行状态未复原”。如实写进说明但不算还原失败：
                # 报成失败会让事务卡在 RecoveryRequired，而 RecoveryRequired 按定义算“尚未还原”，
                # 模块会因此永久无法再 Apply，重试也只会重复同一次失败。
                try {
                    Start-Service -Name $name -ErrorAction Stop
                } catch {
                    return @{ ok = $true; detail = "启动类型已恢复为 Start=$($before.start)，但重启服务失败（$($_.Exception.Message)）；配置已还原，重启系统后生效" }
                }
            }
            return @{ ok = $true; detail = "恢复 Start=$($before.start) 并已重新启动服务" }
        }
        return @{ ok = $true; detail = "恢复 Start=$($before.start)" }
    } catch {
        return @{ ok = $false; detail = $_.Exception.Message }
    }
}

# ============ 计划任务 ============

function Get-TaskList {
    param([Parameter(Mandatory)]$Op)
    $tasks = @(Get-ScheduledTask -TaskPath $Op.path -ErrorAction SilentlyContinue)
    if ($Op.task) { $tasks = @($tasks | Where-Object { $_.TaskName -eq $Op.task }) }
    return $tasks
}

function Test-TaskPermissionDenied {
    <#
    .SYNOPSIS
        判断任务操作失败是否属于「权限不足」。
    .DESCRIPTION
        必须按错误类别/HRESULT 判断，不能匹配错误文本：那串“拒绝访问。/ Access is denied.”是本地化的。
        实测 Disable-ScheduledTask 对受保护任务抛出 CimException，CategoryInfo.Category 为
        PermissionDenied，FullyQualifiedErrorId 里带 HRESULT 0x80070005（E_ACCESSDENIED）。
    #>
    param([Parameter(Mandatory)]$ErrorRecord)

    try {
        if ($ErrorRecord.CategoryInfo.Category -eq [System.Management.Automation.ErrorCategory]::PermissionDenied) { return $true }
    } catch { }
    return ([string]$ErrorRecord.FullyQualifiedErrorId -match '0x80070005')
}

function Resolve-TaskFailureDisposition {
    <#
    .SYNOPSIS
        决定某个任务修改失败时应该「跳过」还是「算失败」。
    .DESCRIPTION
        目录声明的 optionalTasks 只对**权限不足**生效：那类失败代表操作系统有意保护该任务
        （ACL 只给管理员读取+执行），人力和工具都改不了，因此按声明跳过并记录原因。
        其余失败——包括权限不足但未声明的任务——一律算失败，因为那可能是真的出了问题，
        不该被 optionalTasks 顺手掩盖。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$TaskName,
        [Parameter(Mandatory)]$ErrorRecord,
        [AllowEmptyCollection()]$OptionalTasks
    )

    if (@($OptionalTasks | Where-Object { $_ }) -notcontains $TaskName) { return 'Fail' }
    if (-not (Test-TaskPermissionDenied -ErrorRecord $ErrorRecord)) { return 'Fail' }
    return 'Skip'
}

function Invoke-TaskOp {
    param([Parameter(Mandatory)]$Op)
    $before = @()
    try {
        $tasks = @(Get-TaskList -Op $Op | Where-Object { $_.State -ne 'Disabled' })
    } catch {
        return @{ ok = $false; type='task'; target=$Op.path; before=@(); after=$null; detail="无法枚举任务: $($_.Exception.Message)" }
    }
    if ($tasks.Count -eq 0) {
        return @{ ok = $true; type='task'; target=$Op.path; before=@(); after='Disabled'; detail='无可禁用任务(或不存在)，跳过'; skipped=$true }
    }

    # 快照覆盖全部候选任务（含随后跳过/失败的），这样回滚会把所有可能被改过的任务重新启用；
    # 对本来就处于启用状态的任务调用 Enable 是无害的（实测通过）。
    $before = @($tasks | ForEach-Object { @{ path = $_.TaskPath; name = $_.TaskName; state = [string]$_.State } })

    # 逐个处理而不是一遇错就中止：系统里存在 ACL 只给管理员“读取+执行”的计划任务
    # （例如 \Microsoft\Windows\Application Experience\SdbinstMergeDbTask，其安全描述符为
    # (A;;FRFX;;;BA)，连 schtasks 也无法修改，只有 SYSTEM 能改）。此前第一个这样的任务就会让整个
    # 操作抛错，错误信息只有一句“拒绝访问”，既没有指出是哪个任务，也放弃了其余本可禁用的任务。
    $optionalTasks = @($Op.optionalTasks | Where-Object { $_ })
    $disabled = 0
    $failed = @()
    $skippedByPolicy = @()
    foreach ($t in $tasks) {
        try {
            Disable-ScheduledTask -TaskName $t.TaskName -TaskPath $t.TaskPath -ErrorAction Stop | Out-Null
            $disabled++
        } catch {
            # 判定规则见 Resolve-TaskFailureDisposition：只有「已声明 + 权限不足」才跳过。
            # 能改的任务上面已经禁用成功，不会被跳掉。
            if ((Resolve-TaskFailureDisposition -TaskName ([string]$t.TaskName) -ErrorRecord $_ -OptionalTasks $optionalTasks) -eq 'Skip') {
                $skippedByPolicy += "$($t.TaskName)(权限不足，目录已声明为可跳过)"
            } else {
                $failed += "$($t.TaskName)($($_.Exception.Message.Trim()))"
            }
        }
    }

    $ok = ($failed.Count -eq 0)
    $detail = if ($ok -and $disabled -eq 0 -and $skippedByPolicy.Count -gt 0) {
        "无可修改任务（权限不足，目录已声明为可跳过）: $($skippedByPolicy -join ', ')"
    } elseif ($ok) {
        "已禁用 $disabled 个任务" + $(if ($skippedByPolicy.Count -gt 0) { "；跳过 $($skippedByPolicy -join ', ')" } else { '' })
    } else {
        "已禁用 $disabled/$($tasks.Count) 个任务；失败: $($failed -join ', ')" +
            $(if ($skippedByPolicy.Count -gt 0) { "；跳过: $($skippedByPolicy -join ', ')" } else { '' })
    }
    # 一个都没改（全是权限不足被跳过）时是“无操作”，而不是“成功禁用了 0 个”。
    $skipped = ($ok -and $disabled -eq 0 -and $skippedByPolicy.Count -gt 0)
    return @{ ok = $ok; type='task'; target=$Op.path; before=$before; after='Disabled'; detail=$detail; skipped=$skipped }
}

function Undo-TaskOp {
    param([Parameter(Mandatory)]$OpRecord)
    $before = $OpRecord.before
    if ($null -eq $before -or @($before).Count -eq 0) { return @{ ok = $false; detail = '无捕获任务，跳过' } }
    $okCount = 0
    $failed = @()
    $notRestarted = @()
    foreach ($t in @($before)) {
        try {
            Enable-ScheduledTask -TaskName $t.name -TaskPath $t.path -ErrorAction Stop | Out-Null
            $okCount++
        } catch {
            $failed += "$($t.name)($($_.Exception.Message.Trim()))"
            continue
        }

        # 快照记了执行前的运行状态：被禁用会顺带停掉正在运行的任务实例，只调 Enable 会让它
        # 回到“已启用但没在运行”。与服务的处理保持一致——运行状态也尽量复原，复不了就如实说明。
        if ([string]$t.state -eq 'Running') {
            try {
                Start-ScheduledTask -TaskName $t.name -TaskPath $t.path -ErrorAction Stop | Out-Null
            } catch {
                $notRestarted += "$($t.name)($($_.Exception.Message.Trim()))"
            }
        }
    }

    $detail = "已重新启用 $okCount 个任务"
    if ($failed.Count -gt 0) { $detail += "；失败: $($failed -join ', ')" }
    if ($notRestarted.Count -gt 0) { $detail += "；原本在运行但未能重新启动: $($notRestarted -join ', ')" }
    return @{ ok = ($failed.Count -eq 0); detail = $detail }
}

# ============ 通用命令 ============

function Invoke-CommandOp {
    param([Parameter(Mandatory)]$Op)
    try {
        if ($Op.shell -eq 'powershell') {
            $out = powershell.exe -NoProfile -NonInteractive -Command $Op.apply 2>&1
        } else {
            $out = cmd.exe /c $Op.apply 2>&1
        }
        $code = $LASTEXITCODE
        return @{ ok = ($code -eq 0); type='command'; target=($Op.apply.Substring(0, [Math]::Min(80, $Op.apply.Length))); before=$null; after=$null; detail="exit=$code $out" }
    } catch {
        return @{ ok = $false; type='command'; target=$Op.apply; before=$null; after=$null; detail=$_.Exception.Message }
    }
}

function Undo-CommandOp {
    param([Parameter(Mandatory)]$OpRecord, $OpDef)
    if ($null -eq $OpDef -or [string]::IsNullOrEmpty($OpDef.rollback)) {
        return @{ ok = $true; detail = '该命令无还原命令(声明为不可逆或无需还原)，跳过' }
    }
    try {
        if ($OpDef.shell -eq 'powershell') {
            $out = powershell.exe -NoProfile -NonInteractive -Command $OpDef.rollback 2>&1
        } else {
            $out = cmd.exe /c $OpDef.rollback 2>&1
        }
        return @{ ok = ($LASTEXITCODE -eq 0); detail = "exit=$LASTEXITCODE $out" }
    } catch {
        return @{ ok = $false; detail = $_.Exception.Message }
    }
}

# ============ NTFS 可逆操作 ============
# 注：这里曾有一个 hibernation（休眠开关）处理器，已删除。它无法被声明——config/ 里没有该类型，
# modules.schema.json 的 operation.oneOf 也没有 hibernationOperation——所以是死代码；而它的快照用的是
# Test-Path hiberfil.sys 这个代理值，不是权威的 HibernateEnabled。留着它等于给“手写一个 hibernation
# 操作”留一条带不完整快照的后门。要重新实现，请先补 schema，并用注册表键
# HKLM\SYSTEM\CurrentControlSet\Control\Power\HibernateEnabled 做快照。

function Get-FsutilBehavior {
    param([Parameter(Mandatory)][string]$Name)
    $output = fsutil behavior query $Name 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $output -notmatch '(?:=|:)\s*(\d+)') { throw "无法读取 fsutil $Name 状态: $output" }
    return [int]$Matches[1]
}

function Invoke-FsutilOp {
    param([Parameter(Mandatory)]$Op)
    $before = $null
    try {
        $before = @{ value = Get-FsutilBehavior -Name $Op.name }
        fsutil behavior set $Op.name $Op.data | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "fsutil $($Op.name) 设置失败" }
        return @{ ok=$true; type='fsutil'; target=$Op.name; before=$before; after=$Op.data; detail="$($Op.name) -> $($Op.data)" }
    } catch {
        return @{ ok=$false; type='fsutil'; target=$Op.name; before=$before; after=$null; detail=$_.Exception.Message }
    }
}

function Undo-FsutilOp {
    param([Parameter(Mandatory)]$OpRecord)
    if ($null -eq $OpRecord.before -or $null -eq $OpRecord.before.value) { return @{ ok=$false; detail='未捕获 fsutil 原始状态' } }
    try {
        fsutil behavior set $OpRecord.target $OpRecord.before.value | Out-Null
        return @{ ok=($LASTEXITCODE -eq 0); detail="恢复 $($OpRecord.target)=$($OpRecord.before.value)" }
    } catch { return @{ ok=$false; detail=$_.Exception.Message } }
}

# ============ 电源值 (powercfg) ============

function Initialize-PowerNativeApi {
    if ('BaiWindowsTools.PowerNative' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace BaiWindowsTools {
    public static class PowerNative {
        [DllImport("powrprof.dll", SetLastError=true)]
        public static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);
        [DllImport("powrprof.dll", SetLastError=true)]
        public static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid settingGuid, out uint valueIndex);
        [DllImport("powrprof.dll", SetLastError=true)]
        public static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid settingGuid, out uint valueIndex);
        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr memory);
    }
}
'@
}

function Get-PowerCfgValues {
    param([Parameter(Mandatory)]$Op)
    Initialize-PowerNativeApi
    $schemePointer = [IntPtr]::Zero
    $result = [BaiWindowsTools.PowerNative]::PowerGetActiveScheme([IntPtr]::Zero, [ref]$schemePointer)
    if ($result -ne 0 -or $schemePointer -eq [IntPtr]::Zero) { throw "PowerGetActiveScheme 失败: $result" }
    try {
        $scheme = [Runtime.InteropServices.Marshal]::PtrToStructure($schemePointer, [type][guid])
    } finally {
        [void][BaiWindowsTools.PowerNative]::LocalFree($schemePointer)
    }
    $subgroup = [guid]$Op.subgroup
    $setting = [guid]$Op.setting
    [uint32]$ac = 0; [uint32]$dc = 0
    $acResult = [BaiWindowsTools.PowerNative]::PowerReadACValueIndex([IntPtr]::Zero, [ref]$scheme, [ref]$subgroup, [ref]$setting, [ref]$ac)
    $dcResult = [BaiWindowsTools.PowerNative]::PowerReadDCValueIndex([IntPtr]::Zero, [ref]$scheme, [ref]$subgroup, [ref]$setting, [ref]$dc)
    if ($acResult -ne 0 -or $dcResult -ne 0) { throw "PowerReadValueIndex 失败: AC=$acResult, DC=$dcResult" }
    return @{ ac=[int64]$ac; dc=[int64]$dc; scheme=$scheme.ToString() }
}

function Invoke-PowerCfgOp {
    param([Parameter(Mandatory)]$Op)
    $before = $null
    try {
        $before = Get-PowerCfgValues -Op $Op
        powercfg /setacvalueindex $before.scheme $Op.subgroup $Op.setting $Op.data | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '设置 AC 电源值失败' }
        powercfg /setdcvalueindex $before.scheme $Op.subgroup $Op.setting $Op.data | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '设置 DC 电源值失败' }
        powercfg /setactive $before.scheme | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '刷新当前电源计划失败' }
        return @{ ok = $true; type='powercfg'; target="$($Op.subgroup)/$($Op.setting)"; before=$before; after=$Op.data; detail="AC/DC -> $($Op.data)" }
    } catch {
        return @{ ok = $false; type='powercfg'; target="$($Op.subgroup)/$($Op.setting)"; before=$before; after=$null; detail=$_.Exception.Message }
    }
}

function Undo-PowerCfgOp {
    param([Parameter(Mandatory)]$OpRecord, $OpDef)
    $before = $OpRecord.before
    if ($null -eq $before -or $null -eq $before.ac -or $null -eq $before.dc) {
        return @{ ok = $false; detail = '未捕获 AC/DC 原始值，拒绝猜测还原' }
    }
    # 没有记录到原始计划 GUID 时不能回落到当前计划：那等于把原值写进一个当时并不相关的计划，
    # 却报告成“已还原”。宁可拒绝，也不要猜。
    if ([string]::IsNullOrEmpty([string]$before.scheme)) {
        return @{ ok=$false; detail = '未记录原始电源计划 GUID，拒绝把原值写入当前计划' }
    }
    try {
        $scheme = $before.scheme
        powercfg /setacvalueindex $scheme $OpDef.subgroup $OpDef.setting $before.ac | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '恢复 AC 电源值失败' }
        powercfg /setdcvalueindex $scheme $OpDef.subgroup $OpDef.setting $before.dc | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '恢复 DC 电源值失败' }
        powercfg /setactive $scheme | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '刷新当前电源计划失败' }

        # 光看退出码不够：powercfg 可能接受命令却把值钳到别的数字（或被后续策略覆盖）。
        # 注册表、服务、DNS 都已经读回核对，这里同样读回，否则就会“没还原却报成功”。
        $actual = Get-PowerCfgValues -Op $OpDef
        if ([int64]$actual.ac -ne [int64]$before.ac -or [int64]$actual.dc -ne [int64]$before.dc) {
            return @{ ok = $false; detail = "恢复后读回不一致：期望 AC=$($before.ac)/DC=$($before.dc)，实际 AC=$($actual.ac)/DC=$($actual.dc)" }
        }
        return @{ ok = $true; detail = "恢复原始值 AC=$($before.ac), DC=$($before.dc)（已读回核对）" }
    } catch {
        return @{ ok = $false; detail = $_.Exception.Message }
    }
}

# ============ 电源计划 ============

function Test-PowerSchemeExists {
    <#
    .SYNOPSIS
        判断某个电源计划 GUID 是否真的存在 —— 读注册表，而不是看 powercfg /list。
    .DESCRIPTION
        实测 powercfg /list 不可靠：本机注册表里有 16 个电源方案，/list 只列出 3 个，连系统自带的
        “高性能”都不在其中。用它判断“计划是否已存在”会永远得到“不存在”，于是每次 Apply 都创建一个
        重复计划，并把正确性全押在“回滚一定删得掉”上。注册表才是权威来源。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Guid)

    if ([string]::IsNullOrWhiteSpace($Guid)) { return $false }
    return (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\$Guid")
}

function Get-PowerSchemeFriendlyName {
    <#
    .SYNOPSIS
        读取某个电源计划在注册表里的显示名（不存在时返回空串）。
    .NOTES
        powercfg /changename 即使失败也可能返回 0，因此改名之后必须回读核对，
        否则“名字没改成”会被当成成功（本项目对“不核对就报成功”一贯是拒绝的）。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Guid)

    if ([string]::IsNullOrWhiteSpace($Guid)) { return '' }
    $key = "HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\$Guid"
    if (-not (Test-Path $key)) { return '' }
    return [string](Get-ItemProperty -Path $key -Name FriendlyName -ErrorAction SilentlyContinue).FriendlyName
}

function Get-PowerPlanFilePath {
    <#
    .SYNOPSIS
        把目录里声明的电源计划文件名解析为绝对路径。
    .DESCRIPTION
        计划文件随工具分发在 config\powerplans\ 下。以 lib\Executor.psm1 自身位置反推内容根目录，
        因此源码树（<root>\config\powerplans）与安装目录（{app}\config\powerplans）两种布局都成立。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$File)

    $contentRoot = Split-Path -Parent $PSScriptRoot
    return (Join-Path (Join-Path $contentRoot 'config\powerplans') $File)
}

function Invoke-PowerPlanOp {
    <#
    .SYNOPSIS
        切换电源计划；也可以先从一个 .pow 文件导入自定义计划再切换。
    .DESCRIPTION
        两种形态：
          * 内置计划（用别名或 GUID 指定 target）：不存在时用 powercfg /duplicatescheme 复制一份再切换；
          * 自带计划（声明了 file）：用 powercfg /import 把 config\powerplans\ 下的文件导入到
            **目录里固定的 target GUID**，再切换。固定 GUID 是回滚能精确删除的前提。

        只有本次真正创建/导入的计划才会记入 before.createdGuid，回滚时据此删除；因此回滚之后
        机器上不会留下多余的计划。
    #>
    param([Parameter(Mandatory)]$Op)
    $before = $null
    try {
        $schemeOut = powercfg /getactivescheme 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0 -or $schemeOut -notmatch '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') {
            throw "无法捕获原电源计划: $schemeOut"
        }
        $before = @{ guid=$Matches[1]; name=$schemeOut.Trim(); created=$false; createdGuid=$null }
        $switchTarget = [string]$Op.target
        $detail = '电源计划已切换'

        if ($Op.file) {
            # 自带计划：从文件导入到固定 GUID。
            if ($switchTarget -notmatch '^\{?[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\}?$') {
                throw "从文件导入电源计划时 target 必须是固定 GUID（否则回滚无法精确删除），实际为 '$switchTarget'"
            }
            $importFile = Get-PowerPlanFilePath -File ([string]$Op.file)
            if (-not (Test-Path -LiteralPath $importFile)) {
                throw "电源计划文件不存在: $importFile（应随工具分发在 config\powerplans\ 下）"
            }

            if (Test-PowerSchemeExists -Guid $switchTarget) {
                # 之前已经导入过：只切换，不算本次创建——否则回滚会把不属于本次事务的计划删掉。
                $detail = '电源计划已存在，直接切换'
            } else {
                $importOut = powercfg /import $importFile $switchTarget 2>&1 | Out-String
                if ($LASTEXITCODE -ne 0) { throw "导入电源计划失败: $($importOut.Trim())" }
                # powercfg /import 报告成功不等于计划真的可用（它会在计划其实没落地时也返回 0），
                # 所以这里读注册表确认，避免把“导入没生效”当成成功。
                if (-not (Test-PowerSchemeExists -Guid $switchTarget)) {
                    throw "导入电源计划后注册表里仍找不到 $switchTarget，导入未生效"
                }
                $before.created = $true
                $before.createdGuid = $switchTarget
                $detail = "已从 $($Op.file) 导入电源计划并切换"
            }
            if ($Op.name) {
                powercfg /changename $switchTarget $Op.name | Out-Null
                # 改名要回读核对：powercfg /changename 失败时也可能返回 0。
                # 名字只是显示问题，不足以判定整个操作失败（那会让模块卡在待恢复状态），
                # 但必须如实写进说明，不能假装改好了。
                $actualName = Get-PowerSchemeFriendlyName -Guid $switchTarget
                if ($actualName -cne [string]$Op.name) {
                    $detail += "；注意：改名为「$($Op.name)」未生效，当前显示名是「$actualName」"
                } else {
                    $detail += "；显示名已设为「$actualName」"
                }
            }
        } else {
            $knownAliases = @{ SCHEME_MIN='8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c'; SCHEME_MAX='a1841308-3541-4fab-bc81-f71556f20b4a'; SCHEME_BALANCED='381b4222-f694-41f0-9685-ff5bb260df2e' }
            if ($knownAliases.ContainsKey($switchTarget) -and -not (Test-PowerSchemeExists -Guid $knownAliases[$switchTarget])) {
                $duplicateOut = powercfg /duplicatescheme $switchTarget 2>&1 | Out-String
                if ($LASTEXITCODE -ne 0 -or $duplicateOut -notmatch '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') {
                    throw "无法从模板创建电源计划: $duplicateOut"
                }
                $switchTarget = $Matches[1]
                $before.created = $true
                $before.createdGuid = $switchTarget
                if ($Op.name) { powercfg /changename $switchTarget $Op.name | Out-Null }
                $detail = '已创建电源计划并切换'
            }
        }

        powercfg /S $switchTarget | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "切换电源计划失败: $switchTarget" }
        return @{ ok=$true; type='powerplan'; target=$switchTarget; before=$before; after=$switchTarget; detail=$detail }
    } catch {
        return @{ ok=$false; type='powerplan'; target=$Op.target; before=$before; after=$null; detail=$_.Exception.Message }
    }
}

function Undo-PowerPlanOp {
    param([Parameter(Mandatory)]$OpRecord)
    $before = $OpRecord.before
    if ($null -eq $before -or [string]::IsNullOrEmpty($before.guid)) { return @{ ok=$false; detail='未捕获原电源计划 GUID' } }
    try {
        powercfg /S $before.guid | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "恢复原电源计划失败: $($before.guid)" }
        $detail = "恢复电源计划: $($before.name)"
        if ($before.created -and $before.createdGuid -and $before.createdGuid -ne $before.guid) {
            powercfg /delete $before.createdGuid | Out-Null
            if ($LASTEXITCODE -ne 0) {
                # 原计划已经恢复，系统状态就是原始的；把“多出来的计划删不掉”报成还原失败会让事务
                # 卡在 RecoveryRequired（= 尚未还原），模块再也无法 Apply，而重试只会重复同一次失败。
                # 因此如实说明残留物，但不谎称系统没还原。
                $detail += "; 注意：工具创建的电源计划 $($before.createdGuid) 删除失败，需要时可自行在电源选项中删除"
            } else {
                $detail += "; 已删除工具创建的计划 $($before.createdGuid)"
            }
        }
        return @{ ok=$true; detail=$detail }
    } catch {
        return @{ ok=$false; detail=$_.Exception.Message }
    }
}

# ============ DNS (交互式) ============

function Select-DnsServerAddressesByFamily {
    <#
    .SYNOPSIS
        从 Get-DnsClientServerAddress 的结果里按地址族挑出服务器地址。
    .DESCRIPTION
        该 cmdlet 返回的 AddressFamily 实测是**原始 UInt16**（IPv4=2、IPv6=23），不是带名字的枚举。
        用 -eq 'IPv4' 比较永远为假，列表会被捕获成空数组，于是回滚看到“静态 DNS 但地址为空”
        就走进“重置为 DHCP”分支，把用户原有的静态 DNS 直接抹掉、还报告成功。这个缺陷在真机往返
        核验中被抓到（以太网的静态 AliDNS 被清成 DHCP）。

        单独抽成函数是为了能用合成记录直接锁住这个行为——不需要真的去改网卡。
    .NOTES
        [int] 转换对 UInt16 和带名字的枚举都成立，因此两种返回形态都能正确过滤。
    #>
    [CmdletBinding()]
    param($Records, [Parameter(Mandatory)][int]$AddressFamily)

    return @($Records |
        Where-Object { [int]$_.AddressFamily -eq $AddressFamily } |
        ForEach-Object { $_.ServerAddresses } |
        Where-Object { $_ })
}

function Get-DnsAddressFamilyValue {
    <#
    .SYNOPSIS
        返回 DNS 记录里 IPv4 / IPv6 地址族的数值（与 MSFT_DnsClientServerAddress 的枚举一致）。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][ValidateSet('IPv4','IPv6')][string]$Family)

    return $(if ($Family -eq 'IPv4') { 2 } else { 23 })
}

function Invoke-DnsOp {
    param(
        [Parameter(Mandatory)]$Op,
        [Parameter(Mandatory)]$NicIndex,
        [string[]]$Servers,
        [switch]$Dhcp
    )
    # 捕获阶段放在 try 内：网卡在对话框弹出到真正写入之间被拔掉/禁用是很正常的事，
    # 此时必须返回一条结构化结果（before=$null = 未发生任何写入），而不是把异常抛给调用方。
    try {
        $nic = Get-NetAdapter -InterfaceIndex $NicIndex -ErrorAction Stop
    } catch {
        return @{ ok=$false; type='dns'; target=''; before=$null; after=$null; detail="无法找到网卡 (InterfaceIndex=$NicIndex)：$($_.Exception.Message)" }
    }
    $dnsBefore = @(Get-DnsClientServerAddress -InterfaceIndex $NicIndex -ErrorAction SilentlyContinue)
    $guid = ([string]$nic.InterfaceGuid).Trim('{}')
    $v4Path = "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{$guid}"
    $v6Path = "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{$guid}"
    $v4Static = [string](Get-ItemProperty -Path $v4Path -Name NameServer -ErrorAction SilentlyContinue).NameServer
    $v6Static = [string](Get-ItemProperty -Path $v6Path -Name NameServer -ErrorAction SilentlyContinue).NameServer
    # 按地址族取服务器列表。比较必须走数值：该 cmdlet 返回的是原始 UInt16 而不是带名字的枚举，
    # 详见 Select-DnsServerAddressesByFamily 的说明（写错这一步会直接抹掉用户的静态 DNS）。
    $before = @{
        nic      = $nic.Name
        index    = $NicIndex
        staticV4 = -not [string]::IsNullOrWhiteSpace($v4Static)
        staticV6 = -not [string]::IsNullOrWhiteSpace($v6Static)
        v4       = Select-DnsServerAddressesByFamily -Records $dnsBefore -AddressFamily (Get-DnsAddressFamilyValue -Family 'IPv4')
        v6       = Select-DnsServerAddressesByFamily -Records $dnsBefore -AddressFamily (Get-DnsAddressFamilyValue -Family 'IPv6')
    }
    try {
        if ($Dhcp) {
            Set-DnsClientServerAddress -InterfaceIndex $NicIndex -ResetServerAddresses -ErrorAction Stop
            $after = 'DHCP'
        } else {
            Set-DnsClientServerAddress -InterfaceIndex $NicIndex -ServerAddresses @($Servers) -ErrorAction Stop
            $after = @($Servers)
        }
        return @{ ok = $true; type='dns'; target=$nic.Name; before=$before; after=$after; detail="DNS 已设置于 $($nic.Name)" }
    } catch {
        return @{ ok = $false; type='dns'; target=$nic.Name; before=$before; after=$null; detail=$_.Exception.Message }
    }
}

function Undo-DnsOp {
    param([Parameter(Mandatory)]$OpRecord)
    $before = $OpRecord.before
    if ($null -eq $before -or [string]::IsNullOrEmpty($before.nic)) { return @{ ok = $false; detail = '无捕获数据' } }
    try {
        $staticServers = @()
        if ($before.staticV4) { $staticServers += @($before.v4) }
        if ($before.staticV6) { $staticServers += @($before.v6) }

        # 原本是静态 DNS 却没记下任何服务器地址，说明快照不完整：此时“重置为 DHCP”会直接抹掉
        # 用户的原始配置。宁可拒绝还原并说明原因，也不要猜——这正是上面 AddressFamily 比较写错
        # 时真实发生过的行为（回滚把静态 DNS 清成 DHCP，还报告成功）。
        if ($staticServers.Count -eq 0 -and ($before.staticV4 -or $before.staticV6)) {
            return @{ ok = $false; detail = '原始状态为静态 DNS，但快照中没有记录服务器地址；拒绝重置为 DHCP，否则会丢失原有配置' }
        }

        # 先整体重置为 DHCP，再写回原本静态的地址族。只调用一次 -ServerAddresses、指望“未列出的
        # 地址族不受影响”是不可靠的：那属于该 cmdlet 未文档化的行为，而原本是 DHCP 的地址族一旦
        # 被一并改成静态，回滚就会把它永久钉在静态地址上，却报告成“已恢复”。
        Set-DnsClientServerAddress -InterfaceAlias $before.nic -ResetServerAddresses -ErrorAction Stop

        if ($staticServers.Count -eq 0) {
            # DHCP 情况下实际服务器由路由器下发，无法逐值比对，因此核对“静态配置确实已清除”。
            $leftover = Get-DnsStaticNameServer -InterfaceAlias $before.nic
            if ($leftover) {
                return @{ ok = $false; detail = "已重置为 DHCP，但网卡仍留有静态 DNS 配置（$leftover），未完全还原" }
            }
            return @{ ok = $true; detail = "已恢复 DHCP 自动 DNS ($($before.nic))" }
        }

        Set-DnsClientServerAddress -InterfaceAlias $before.nic -ServerAddresses $staticServers -ErrorAction Stop

        # 静态 DNS 可以逐值核对，读回来比对，避免又一次“没生效却报成功”。
        # 必须按地址族分别读取：不带 -AddressFamily 时返回的是一个把 IPv4 与 IPv6 混在一起的列表，
        # 拿它去和只含 IPv4 的期望值比较必然不等，会误报“未复原”（实测踩到过）。
        $mismatch = @()
        foreach ($family in @(
                @{ Name = 'IPv4'; Static = $before.staticV4; Expected = @($before.v4) },
                @{ Name = 'IPv6'; Static = $before.staticV6; Expected = @($before.v6) })) {
            if (-not $family.Static -or $family.Expected.Count -eq 0) { continue }
            $actual = @((Get-DnsClientServerAddress -InterfaceAlias $before.nic -AddressFamily $family.Name -ErrorAction SilentlyContinue).ServerAddresses)
            if ((@($family.Expected | Sort-Object -Unique) -join ',') -ne (@($actual | Sort-Object -Unique) -join ',')) {
                $mismatch += "$($family.Name) 期望 $($family.Expected -join ', ') 实际 $($actual -join ', ')"
            }
        }
        if ($mismatch.Count -gt 0) {
            return @{ ok = $false; detail = '恢复静态 DNS 后读回不一致：' + ($mismatch -join '；') }
        }
        return @{ ok = $true; detail = "已恢复原始静态 DNS: $($staticServers -join ', ')" }
    } catch {
        return @{ ok = $false; detail = $_.Exception.Message }
    }
}

function Get-DnsStaticNameServer {
    <#
    .SYNOPSIS
        读取某网卡在注册表里遗留的静态 DNS 配置（IPv4/IPv6），用于核对“是否真的恢复了 DHCP”。
    .NOTES
        DHCP 下发的服务器地址无法逐值比对，但“静态配置是否已清除”可以：它就是 NameServer 值本身。
    #>
    param([Parameter(Mandatory)][string]$InterfaceAlias)
    try {
        $nic = Get-NetAdapter -InterfaceAlias $InterfaceAlias -ErrorAction Stop
    } catch {
        return ''
    }
    $guid = ([string]$nic.InterfaceGuid).Trim('{}')
    $left = @()
    foreach ($path in @(
            "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{$guid}",
            "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{$guid}")) {
        $value = [string](Get-ItemProperty -Path $path -Name NameServer -ErrorAction SilentlyContinue).NameServer
        if (-not [string]::IsNullOrWhiteSpace($value)) { $left += $value }
    }
    return ($left -join '; ')
}

# ============ AppX 后台限制（不卸载、不删除文件） ============

function Invoke-AppxBackgroundOp {
    param([Parameter(Mandatory)]$Op, [Parameter(Mandatory)][string[]]$PackageNames)
    $captured = @(); $changed = 0; $failed = @()
    foreach ($name in $PackageNames) {
        $pkgs = @(Get-AppxPackage -Name $name -ErrorAction SilentlyContinue)
        if ($pkgs.Count -eq 0) { $failed += "$name(不存在)"; continue }
        foreach ($pkg in $pkgs) {
            try {
                $path = "HKCU:\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\$($pkg.PackageFamilyName)"
                $beforeDisabled = Get-RegCapture -Path $path -Name 'Disabled'
                $beforeManaged = Get-RegCapture -Path $path -Name 'DisabledByUser'
                # 先登记快照再写入，确保第二次写入失败时第一次写入仍可回滚。
                $captured += @{ package=$pkg.Name; path=$path; disabled=$beforeDisabled; disabledByUser=$beforeManaged }
                if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
                New-ItemProperty -Path $path -Name 'Disabled' -Value 1 -PropertyType DWord -Force | Out-Null
                New-ItemProperty -Path $path -Name 'DisabledByUser' -Value 1 -PropertyType DWord -Force | Out-Null
                $changed++
            } catch { $failed += "$name($($_.Exception.Message))" }
        }
    }
    # skipped 只表示“确实没有可做的操作”（没有勾选、也没有匹配到包）。曾经把它写成 changed -eq 0，
    # 于是“所有选中的包都不存在”也被算作跳过：模块级统计会排除跳过的操作，最终把一次彻底失败
    # 报成 Ok/Applied，用户以为后台限制生效了，实际一个包都没改到。快照同理，什么都没捕获时
    # 必须是 $null，否则空数组会让 hasChanges 变成 true，把一个没改过系统的失败记成待恢复。
    $nothingToDo = ($changed -eq 0 -and $failed.Count -eq 0)
    return @{
        ok      = ($failed.Count -eq 0)
        type    = 'appxBackground'
        target  = ($PackageNames -join ', ')
        before  = $(if ($captured.Count -gt 0) { $captured } else { $null })
        after   = 'background-disabled'
        detail  = "限制 $changed 个包；失败: $($failed -join ', ')"
        skipped = $nothingToDo
    }
}

function Undo-AppxBackgroundOp {
    param([Parameter(Mandatory)]$OpRecord)
    $okCount=0; $failCount=0
    foreach ($item in @($OpRecord.before)) {
        foreach ($pair in @(@{name='Disabled'; capture=$item.disabled}, @{name='DisabledByUser'; capture=$item.disabledByUser})) {
            $record = @{ target="$($item.path)\$($pair.name)"; before=$pair.capture }
            $result = Undo-RegistryOp -OpRecord $record
            if ($result.ok) { $okCount++ } else { $failCount++ }
        }
    }
    return @{ ok=($failCount -eq 0); detail="恢复 $okCount 个后台权限值，失败 $failCount" }
}

# ============ 系统还原点 ============

function Invoke-RestorePointOp {
    <#
    .SYNOPSIS
        创建系统还原点。这是「动作」而不是「状态变更」：没有可回滚的原值，因此快照恒为 $null。
    .NOTES
        skipped 只在**成功**时为真。此前它无条件为真，于是失败也被记成 Skipped，而模块级统计会把
        跳过的操作排除在成功判定之外——结果「还原点根本没创建」被报成「Succeeded」。对一个专门用来
        给用户留后路的模块，谎报成功是最危险的一种失败：用户会以为有还原点可以退，实际没有。
    #>
    try {
        $result = New-ToolRestorePoint -Description 'BaiWindowsTools 手动创建'
        $created = [bool]$result.Ok
        return @{ ok=$created; type='restorePoint'; target='SystemRestore'; before=$null; after=$result.Detail
                  detail=$result.Detail; skipped=$created }
    } catch {
        return @{ ok=$false; type='restorePoint'; target='SystemRestore'; before=$null; after=$null
                  detail=$_.Exception.Message; skipped=$false }
    }
}

# ============ 重启资源管理器（动作型操作） ============

# 「动作」型操作：执行的是一个动作，没有可回滚的原值（快照恒为 $null）。它与「状态变更」的区别
# 必须在两处同时生效，否则会自相矛盾：
#   * Invoke-ModuleApply 不为动作型操作置 hasChanges —— 否则「重启资源管理器」会被自己上一次的记录
#     挡住，每想再点一次都得先做一次毫无意义的回滚；
#   * 回滚时按「没有东西需要还原」处理，而不是掉进未知类型分支去报一次假失败。
# 判定依据是**记录的 provider 字段**，因此回滚路径不需要目录也能得出同样结论。
$script:ActionOperationTypes = @('restorePoint', 'restartExplorer')

function Test-ExplorerAutoRestartEnabled {
    <#
    .SYNOPSIS
        判断本机 Winlogon 会不会在 shell 退出后自动重启它。
    .DESCRIPTION
        结束 explorer.exe 之后由 Winlogon 重建 shell，是唯一能保证新 shell 以**用户自己的完整性
        级别**运行的途径：Winlogon 在用户会话里拉起它。若改由提权后的执行服务去 Start-Process，
        新 shell 会带着高完整性运行——那等于把整个桌面会话提权，比「重启失败」危险得多，所以这里
        只结束进程、绝不自己启动它。

        而这条路径成立的前提是 Winlogon 的 AutoRestartShell 不为 0。为 0 时不会有任何东西把 shell
        拉回来，用户会得到一个没有任务栏、没有桌面的会话，因此必须 fail-closed：先拒绝执行，
        而不是先把进程杀掉再报失败。值不存在时按 Windows 默认（自动重启）处理。
    #>
    [CmdletBinding()]
    param(
        # 默认读本机 Winlogon。参数化的唯一目的是让测试可以用一个临时键锁住「=0 就拒绝执行」
        # 这条 fail-closed 分支——本机 AutoRestartShell=1，否则那条分支永远测不到。
        [string]$KeyPath = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    )

    try {
        $value = (Get-ItemProperty -Path $KeyPath -Name 'AutoRestartShell' -ErrorAction Stop).AutoRestartShell
    } catch {
        return @{ Ok = $true; Value = $null; Reason = '未显式设置 AutoRestartShell，按 Windows 默认（自动重启）处理' }
    }
    if ($null -eq $value) {
        return @{ Ok = $true; Value = $null; Reason = '未显式设置 AutoRestartShell，按 Windows 默认（自动重启）处理' }
    }
    if ([int]$value -eq 0) {
        return @{
            Ok = $false
            Value = 0
            Reason = '本机 Winlogon 的 AutoRestartShell=0（shell 退出后不会被自动重启），结束 explorer.exe 会留下没有任务栏与桌面的会话。已拒绝执行，未结束任何进程。'
        }
    }
    return @{ Ok = $true; Value = [int]$value; Reason = '' }
}

function Invoke-RestartExplorerOp {
    <#
    .SYNOPSIS
        重启 explorer.exe：让任务栏、桌面图标、右键菜单这类由 Explorer 读的注册表改动立即生效。
    .DESCRIPTION
        这是「动作」而不是「状态变更」：它不改任何配置，也没有可回滚的原值，快照恒为 $null，
        因此不产生需要还原的记录（见 $script:ActionOperationTypes）。

        判断是否真的重启成功，靠的是「旧 PID 全部消失、并且出现了新的 explorer 进程」，
        而不是命令的退出码：Stop-Process 成功只说明结束请求被接受。
    #>
    [CmdletBinding()]
    param()

    $existing = @(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)
    if ($existing.Count -eq 0) {
        return @{ ok=$true; type='restartExplorer'; target='explorer.exe'; before=$null; after=$null
                  detail='本机当前没有正在运行的资源管理器进程，无需重启'; skipped=$true }
    }

    $guard = Test-ExplorerAutoRestartEnabled
    if (-not $guard.Ok) {
        return @{ ok=$false; type='restartExplorer'; target='explorer.exe'; before=$null; after=$null
                  detail=$guard.Reason; skipped=$false }
    }

    $oldPids = @($existing | ForEach-Object { [int]$_.Id })
    # 注意不要把循环变量命名为 $pid：那是 PowerShell 的自动变量（当前进程 ID）。
    foreach ($processId in $oldPids) {
        Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
    }

    # 逐个结束之后必须读回核对：Stop-Process 不抛异常只说明结束请求被接受，进程可能还在。
    $killDeadline = (Get-Date).AddSeconds(10)
    $alive = @($oldPids)
    while ($alive.Count -gt 0 -and (Get-Date) -lt $killDeadline) {
        Start-Sleep -Milliseconds 300
        $alive = @($oldPids | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
    }
    if ($alive.Count -gt 0) {
        return @{ ok=$false; type='restartExplorer'; target='explorer.exe'; before=$null; after=$null
                  detail="仍有资源管理器进程没有结束（PID: $($alive -join ', ')），本次重启未完成。可能有进程被其他程序占用或占用提升的权限。"
                  skipped=$false }
    }

    # 等 Winlogon 把 shell 拉起来。旧 PID 必须全部消失、并且出现新 PID，才算真的重启过。
    $deadline = (Get-Date).AddSeconds(30)
    $newPids = @()
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $newPids = @(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue |
            Where-Object { $oldPids -notcontains [int]$_.Id } | ForEach-Object { [int]$_.Id })
        if ($newPids.Count -gt 0) { break }
    }

    if ($newPids.Count -eq 0) {
        return @{ ok=$false; type='restartExplorer'; target='explorer.exe'; before=$null; after=$null
                  detail=("已结束 $($oldPids.Count) 个资源管理器进程，但 30 秒内没有等到系统重新启动它" +
                          "（AutoRestartShell=$($guard.Value)）。任务栏可能不会自行恢复：请在任务管理器里" +
                          "「运行新任务」并输入 explorer.exe。")
                  skipped=$false }
    }

    $suffix = if ([string]::IsNullOrWhiteSpace([string]$guard.Value)) { "；$($guard.Reason)" } else { '' }
    return @{ ok=$true; type='restartExplorer'; target='explorer.exe'; before=$null
              after="explorer.exe 已重新启动（新 PID: $($newPids -join ', ')）"
              detail="已结束 $($oldPids.Count) 个资源管理器进程，系统已重新启动它（新 PID: $($newPids -join ', ')）。任务栏与已打开的资源管理器窗口会闪一下再回来（窗口不会自动恢复）$suffix"
              skipped=$false }
}

# ============ 模块级 Apply / Rollback ============

function Invoke-SingleModuleOp {
    param([Parameter(Mandatory)]$Op, $Override)
    switch ([string]$Op.type) {
        'registry'       { return Invoke-RegistryOp -Op $Op -Override $Override }
        'registryAppend' { return Invoke-RegistryAppendOp -Op $Op }
        'registryEach'   { return Invoke-RegistryEachOp -Op $Op }
        'service'        { return Invoke-ServiceOp -Op $Op }
        'task'           { return Invoke-TaskOp -Op $Op }
        'command'        { return Invoke-CommandOp -Op $Op }
        'fsutil'         { return Invoke-FsutilOp -Op $Op }
        'powercfg'       { return Invoke-PowerCfgOp -Op $Op }
        'powerplan'      { return Invoke-PowerPlanOp -Op $Op }
        'restorePoint'   { return Invoke-RestorePointOp }
        'restartExplorer' { return Invoke-RestartExplorerOp }
        'dns' {
            if ($Override) {
                return Invoke-DnsOp -Op $Op -NicIndex $Override.NicIndex -Servers @($Override.Servers) -Dhcp:([bool]$Override.Dhcp)
            }
            return @{ ok=$false; type='dns'; target=''; before=$null; after=$null; detail='缺少交互参数' }
        }
        'appxBackground' {
            if ($Override -and $Override.PackageNames) { return Invoke-AppxBackgroundOp -Op $Op -PackageNames $Override.PackageNames }
            # 目录以 patterns 声明的操作不需要用户选择：模式本身就是选择结果。
            # 之前只有文本界面自行展开模式，导致同一条目录定义在引擎里无法执行。
            if ($Op.patterns) {
                $matched = @()
                foreach ($pattern in @($Op.patterns)) {
                    $matched += @(Get-AppxPackage -Name $pattern -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
                }
                $matched = @($matched | Sort-Object -Unique)
                if ($matched.Count -eq 0) {
                    return @{ ok=$true; type='appxBackground'; target=($Op.patterns -join ', '); before=@(); after=$null; detail='未发现匹配的应用，按无操作跳过'; skipped=$true }
                }
                return Invoke-AppxBackgroundOp -Op $Op -PackageNames $matched
            }
            return @{ ok=$false; type='appxBackground'; target=''; before=@(); after=$null; detail='未选择任何包' }
        }
        'locked' { return @{ ok=$false; type='locked'; target=$Op.name; before=$null; after=$null; detail='该操作无法保证完全可逆，已锁定执行' } }
        default { return @{ ok=$false; type=$Op.type; target=''; before=$null; after=$null; detail="未知操作类型: $($Op.type)" } }
    }
}

function Get-OperationRollbackSnapshot {
    param([Parameter(Mandatory)]$Op)
    switch ([string]$Op.type) {
        'command' {
            return [pscustomobject]@{ shell=[string]$Op.shell; rollback=[string]$Op.rollback }
        }
        'powercfg' {
            return [pscustomobject]@{ subgroup=[string]$Op.subgroup; setting=[string]$Op.setting }
        }
        default { return $null }
    }
}

function Get-OperationOverride {
    <#
    .SYNOPSIS
        按 operationId 取出交互式选项。
    .DESCRIPTION
        优先使用以 operationId 为键的选项表。位置式数组仅作为过渡兼容保留：
        目录一旦重排操作顺序，位置索引就会把选项错配给别的操作——这是必须避免的。
    #>
    param(
        [AllowNull()]$OpOverrides,
        # 只读操作可能没有 operationId（生产目录为可写操作强制要求），此时按“没有选项”处理，
        # 而不是让参数绑定失败导致整个模块无法执行。
        [AllowEmptyString()][string]$OperationId = '',
        [int]$Position = -1
    )

    if ($null -eq $OpOverrides) { return $null }

    if ($OpOverrides -is [System.Collections.IDictionary]) {
        if (-not [string]::IsNullOrEmpty($OperationId) -and $OpOverrides.Contains($OperationId)) {
            return $OpOverrides[$OperationId]
        }
        return $null
    }

    $list = @($OpOverrides)
    if ($Position -ge 0 -and $list.Count -gt $Position) { return $list[$Position] }
    return $null
}

function Invoke-ModuleOps {
    # Compatibility API: execute operations without journaling. Production Apply uses the per-op path below.
    param(
        [Parameter(Mandatory)]$Module,
        [Parameter(Mandatory)][AllowEmptyCollection()]$OpOverrides
    )
    $results = @()
    $opIndex = -1
    foreach ($op in @($Module.ops)) {
        $opIndex++
        $override = Get-OperationOverride -OpOverrides $OpOverrides -OperationId ([string]$op.operationId) -Position $opIndex
        $results += Invoke-SingleModuleOp -Op $op -Override $override
    }
    return $results
}

function Get-OperationResultProperty {
    <#
    .SYNOPSIS
        读取处理器返回结果里的字段，兼容 Hashtable 与 pscustomobject 两种形态。
    .DESCRIPTION
        处理器统一返回 @{...} 哈希表，而 Hashtable 的 PSObject.Properties **只暴露它自身的 .NET 属性**
        （Count/Keys/Values/IsReadOnly…），键并不在其中。所以 `$result.PSObject.Properties['skipped']`
        恒为 $null，所有处理器返回的 skipped 都被静默当成 $false。后果是连锁的：

          * 被跳过的操作（可选服务不存在、无可禁用任务、还原点）在账本里记成“已应用”而非“已跳过”；
          * 它们还会把 hasChanges 置为 true，让一次“什么都没做”的 Apply 也要求回滚；
          * 回滚时这些操作用空快照去还原，报 RollbackFailed，事务停在 RecoveryRequired，
            而 RecoveryRequired 按定义算“尚未还原”，模块从此再也无法 Apply。

        真机往返核验正是在这里抓到问题：SVC-01 的两个 optional 服务在本机不存在，于是整条模块被卡死。
    #>
    [CmdletBinding()]
    param($Result, [Parameter(Mandatory)][string]$Name, $Default = $null)

    if ($null -eq $Result) { return $Default }
    if ($Result -is [System.Collections.IDictionary]) {
        if ($Result.Contains($Name)) { return $Result[$Name] }
        return $Default
    }
    if ($Result.PSObject.Properties[$Name]) { return $Result.$Name }
    return $Default
}

function Test-OperationNothingToUndo {
    <#
    .SYNOPSIS
        判断一条已落盘的操作是否“没有东西需要还原”。
    .DESCRIPTION
        满足以下任一条件即为真（command 除外，它的还原依赖 rollback 命令，见下）：

        1. 应用时状态就是 Failed，且没有原始快照。处理器契约保证“捕获失败即中止、绝不写入”
           （Get-RegCapture 在写入前抛出；服务/电源/fsutil 都在写入前捕获），所以此时确实没改过系统。
        2. 既没有原始快照，也没有后置状态。记录里连“改成了什么”都没有，工具本来就无从还原，
           把一个无法还原的历史记录记成“回滚失败”，只会让模块永久不可用。

        若快照缺失但后置状态存在（账本损坏或旧格式迁移），说明确实改过、却无法还原——
        此时不做短路，仍然走真实还原路径并如实报失败，绝不谎报已还原。

        command 类型天然没有快照（副作用在命令内部），因此永远不短路。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Record, [Parameter(Mandatory)][string]$Provider)

    if ($Provider -eq 'command') { return $false }
    # 「动作」型操作永远没有可还原的原值（重启进程、创建还原点）：快照恒为 $null，而 after 里
    # 写的是这次动作的结果说明，不是“改成了什么值”，不能拿它当“确实改过、需要还原”的证据。
    if ($script:ActionOperationTypes -contains $Provider) { return $true }
    if (-not (Test-OperationSnapshotMissing -Record $Record -Provider $Provider)) { return $false }

    $status = [string](Get-OperationResultProperty -Result $Record -Name 'status' -Default '')
    if ($status -eq 'Failed') { return $true }

    return ($null -eq (Get-OperationResultProperty -Result $Record -Name 'after'))
}

function Invoke-ModuleApply {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Module,
        [Parameter(Mandatory)][AllowEmptyCollection()]$OpOverrides,
        [string]$RequestId,
        [string]$TargetUserSid,
        $ConfirmedRisk
    )
    if ($Module.locked) {
        return @{ Ok=$false; Results=@(@{ ok=$false; type='locked'; target=$Module.id; before=$null; after=$null; detail='该模块无法保证完全可逆，核心引擎已拒绝执行' }) }
    }
    if (-not $Module.readOnly -and (Get-ModuleLastApply -ModuleId $Module.id)) {
        return @{ Ok=$false; Results=@(@{ ok=$false; type='guard'; target=$Module.id; before=$null; after=$null; detail='该模块已有未回滚记录；请先 Rollback，防止覆盖原始快照' }) }
    }

    # Reject invalid writable operation identities before any system mutation.
    if (-not $Module.readOnly) {
        $seenOperationIds = @{}
        foreach ($op in @($Module.ops)) {
            $operationId = [string]$op.operationId
            if ([string]::IsNullOrWhiteSpace($operationId)) {
                return @{ Ok=$false; Results=@(@{ ok=$false; type='guard'; target=$Module.id; before=$null; after=$null; detail='状态变更操作缺少 operationId，已在执行前拒绝' }) }
            }
            if ($seenOperationIds.ContainsKey($operationId)) {
                return @{ Ok=$false; Results=@(@{ ok=$false; type='guard'; target=$Module.id; before=$null; after=$null; detail="模块内 operationId 重复: $operationId" }) }
            }
            $seenOperationIds[$operationId] = $true
        }
    }

    $beginArgs = @{ ModuleId=[string]$Module.id; Action='apply' }
    if ($PSBoundParameters.ContainsKey('RequestId')) { $beginArgs.RequestId = $RequestId }
    if ($PSBoundParameters.ContainsKey('TargetUserSid')) { $beginArgs.TargetUserSid = $TargetUserSid }
    if ($PSBoundParameters.ContainsKey('ConfirmedRisk')) { $beginArgs.ConfirmedRisk = $ConfirmedRisk }
    $transaction = Begin-JournalTransaction @beginArgs
    Set-JournalTransactionState -TransactionId $transaction.id -State Applying

    # 可逆性校验必须在事务开始之后执行：探针会真实写入并尝试删除目标值，
    # 若删除被外部策略挡回，留下的状态也必须进入账本，绝不能成为未记录的变更。
    $reversible = Test-ModuleReversible -Module $Module
    if (-not $reversible.Ok) {
        $failedOp = $reversible.FailedOp
        # 校验失败的操作不再只有注册表一种，因此目标描述要按操作实际有哪些字段来拼，
        # 否则非注册表操作会在账本里留下一个没有信息量的 "\"。
        $target = if (-not [string]::IsNullOrWhiteSpace([string]$failedOp.path)) {
            "$($failedOp.path)\$($failedOp.name)"
        } elseif (-not [string]::IsNullOrWhiteSpace([string]$failedOp.name)) {
            [string]$failedOp.name
        } else {
            [string]$failedOp.operationId
        }
        Commit-JournalOperation -TransactionId $transaction.id `
            -OperationId ([string]$failedOp.operationId) -Provider ([string]$failedOp.type) -Target $target `
            -Before $reversible.Capture -After $reversible.Leftover -Status 'Failed' -Error $reversible.Reason `
            -Detail '可逆性校验未通过：已拒绝执行该模块' `
            -StartedAt ([DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)) `
            -CompletedAt ([DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)) `
            -Rollback (Get-OperationRollbackSnapshot -Op $failedOp) | Out-Null
        $hasLeftover = -not [string]::IsNullOrEmpty([string]$reversible.Leftover)
        Set-JournalTransactionState -TransactionId $transaction.id `
            -State $(if ($hasLeftover) { 'RecoveryRequired' } else { 'Failed' }) -HasChanges $hasLeftover
        return @{
            Ok = $false
            Results = @(@{ ok=$false; type='reversibility'; operationId=[string]$failedOp.operationId; provider='reversibility'; target=$target; before=$reversible.Capture; after=$reversible.Leftover; detail=$reversible.Reason })
            TransactionId = $transaction.id
        }
    }

    $results = @()
    $hasChanges = $false
    $opIndex = -1
    foreach ($op in @($Module.ops)) {
        $opIndex++
        $override = Get-OperationOverride -OpOverrides $OpOverrides -OperationId ([string]$op.operationId) -Position $opIndex
        $startedAt = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        try {
            $result = Invoke-SingleModuleOp -Op $op -Override $override
        } catch {
            $result = @{ ok=$false; type=[string]$op.type; target=''; before=$null; after=$null; detail=$_.Exception.Message }
        }
        $completedAt = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        # 必须用兼容访问器：处理器返回的是哈希表，$result.PSObject.Properties['skipped'] 恒为 $null，
        # 详见 Get-OperationResultProperty。
        $skipped = [bool](Get-OperationResultProperty -Result $result -Name 'skipped' -Default $false)
        $provider = if ([string]::IsNullOrWhiteSpace([string]$result.type)) { [string]$op.type } else { [string]$result.type }
        $status = if ($skipped) { 'Skipped' } elseif ([bool]$result.ok) { 'Applied' } else { 'Failed' }
        $errorText = if ([bool]$result.ok -or $skipped) { $null } else { [string]$result.detail }
        $operationId = [string]$op.operationId
        if ([string]::IsNullOrWhiteSpace($operationId)) { $operationId = "readonly:$($transaction.id):$opIndex" }
        $rollbackSnapshot = Get-OperationRollbackSnapshot -Op $op

        # 让返回结果自描述。operationId 原先只在账本提交时才拼装，返回给调用方的结果里没有它，
        # 于是执行服务的 OperationCompleted 事件与模块结果里的 operationId 一直是空的——
        # 出问题时只留下一段文本，无法指出是哪个操作。
        $result.operationId = $operationId
        $result.provider = $provider

        # This is intentionally the first action after the handler returns: every returned mutation result is durable.
        Commit-JournalOperation -TransactionId $transaction.id -OperationId $operationId -Provider $provider `
            -Target ([string]$result.target) -Before $result.before -After $result.after -Status $status `
            -Error $errorText -Detail ([string]$result.detail) -StartedAt $startedAt -CompletedAt $completedAt `
            -Rollback $rollbackSnapshot -Skipped:$skipped | Out-Null
        $results += $result

        if (-not $Module.readOnly -and -not $skipped -and -not ($script:ActionOperationTypes -contains [string]$op.type) -and ([bool]$result.ok -or $null -ne $result.before)) {
            $hasChanges = $true
        }
    }

    $ok = @($results | Where-Object {
        -not $_.ok -and -not [bool](Get-OperationResultProperty -Result $_ -Name 'skipped' -Default $false)
    }).Count -eq 0
    if ($ok) { $finalState = 'Applied' }
    elseif ($hasChanges) { $finalState = 'RecoveryRequired' }
    else { $finalState = 'Failed' }
    Set-JournalTransactionState -TransactionId $transaction.id -State $finalState -HasChanges $hasChanges
    return @{ Ok=$ok; Results=$results; TransactionId=$transaction.id; State=$finalState }
}

function Find-OperationDefinitionById {
    param([Parameter(Mandatory)]$Module, [Parameter(Mandatory)][string]$OperationId)
    $matches = @($Module.ops | Where-Object { [string]$_.operationId -eq $OperationId })
    if ($matches.Count -eq 1) { return $matches[0] }
    return $null
}

function Get-RollbackDefinition {
    param([Parameter(Mandatory)]$OpRecord, [Parameter(Mandatory)]$Module)
    if ($OpRecord.PSObject.Properties['rollback'] -and $null -ne $OpRecord.rollback) {
        return $OpRecord.rollback
    }
    return Find-OperationDefinitionById -Module $Module -OperationId ([string]$OpRecord.operationId)
}

function Test-OperationSnapshotMissing {
    <#
    .SYNOPSIS
        判断一条已落盘的操作是否缺少原始快照——也就是“应用时根本没有写入过”。
    .DESCRIPTION
        所有处理器遵循同一契约：在写入之前先捕获原始状态，捕获失败就中止，绝不写入。
        因此“没有快照”等于“没有改动系统”，回滚它属于“无需还原”，不是“还原失败”。
        把两者混为一谈会造出永久死结：回滚因“无捕获数据”报失败 → 事务被标成
        RecoveryRequired → 而 RecoveryRequired 按定义算“尚未还原”→ 该模块再也无法
        Apply，并且每次回滚都必然以同样的方式再失败一次。触发条件很普通：机器上缺一个
        服务（被精简过的系统）、当前电源计划里没有那个设置项，都会让一个模块彻底卡死。

        只有应用时状态本来就是 Failed 的记录才会走这条短路。状态是 Applied 却没有快照的
        记录（账本损坏、旧格式迁移）仍然走真正的还原路径并如实报失败，绝不谎报已还原。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Record, [Parameter(Mandatory)][string]$Provider)

    $before = if ($Record.PSObject.Properties['before']) { $Record.before } else { $null }

    switch ($Provider) {
        # command 的快照天然为 $null：副作用在命令内部，还原依赖已存或当前目录里的 rollback 命令。
        'command'        { return $false }
        'registry'       { return $null -eq $before }
        'registryAppend' { return $null -eq $before }
        'registryEach'   { return ($null -eq $before) -or (@($before).Count -eq 0) }
        'appxBackground' { return ($null -eq $before) -or (@($before).Count -eq 0) }
        'task'           { return ($null -eq $before) -or (@($before).Count -eq 0) }
        'service'        { return ($null -eq $before) -or ($null -eq $before.start) }
        'fsutil'         { return ($null -eq $before) -or ($null -eq $before.value) }
        'powercfg'       { return ($null -eq $before) -or ($null -eq $before.ac) }
        'powerplan'      { return ($null -eq $before) -or [string]::IsNullOrEmpty([string]$before.guid) }
        'dns'            { return ($null -eq $before) -or [string]::IsNullOrEmpty([string]$before.nic) }
        # 还原点是「动作」：没有原值、也没有可还原的状态，快照恒为 $null。因此它永远属于
        # “没有东西需要还原”，失败时也不会把模块卡在 RecoveryRequired。
        'restorePoint'   { return $true }
        # 重启资源管理器同样是「动作」：它改的是进程而不是配置，没有原值可还原。
        'restartExplorer' { return $true }
        default          { return $false }
    }
}

function Invoke-TransactionRollback {
    <#
    .SYNOPSIS
        按不可变事务 ID 精确回滚一条 Apply 事务。
    .DESCRIPTION
        历史页使用此入口，绝不按模块 ID 猜“最近一次”。只接受未回滚的 apply 事务；
        模块 ID 与当前目录不一致、事务状态不可回滚、操作定义缺失时均失败关闭。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Module,
        [Parameter(Mandatory)][string]$SourceTransactionId,
        [string]$RequestId,
        [string]$TargetUserSid,
        $ConfirmedRisk
    )

    $source = Get-JournalTransactionById -TransactionId $SourceTransactionId
    if ($null -eq $source) {
        return @{ Ok=$false; Results=@(); Detail="账本中不存在事务: $SourceTransactionId" }
    }
    if ([string]$source.action -ne 'apply') {
        return @{ Ok=$false; Results=@(); Detail="事务 $SourceTransactionId 不是 Apply 事务，拒绝回滚" }
    }
    if ([string]$source.moduleId -ne [string]$Module.id) {
        return @{ Ok=$false; Results=@(); Detail="事务属于模块 $($source.moduleId)，与请求模块 $($Module.id) 不一致" }
    }
    # 被中断的 Apply（Pending/Applying）同样要能回滚：工作进程被杀时账本里已落盘的操作代表真实
    # 发生过的修改，若拒绝回滚，工具就变成“改了系统却改不回去”。判定复用账本的统一语义。
    $rollbackable = [string]$source.state -in @('Applied','RecoveryRequired','RollingBack')
    if (-not $rollbackable) { $rollbackable = Test-JournalApplyActive -Transaction $source }
    if (-not $rollbackable) {
        return @{ Ok=$false; Results=@(); Detail="事务状态 $($source.state) 不允许回滚" }
    }
    if ($source.reverted) {
        return @{ Ok=$false; Results=@(); Detail="事务 $SourceTransactionId 已经回滚" }
    }

    $beginArgs = @{ ModuleId=[string]$Module.id; Action='rollback'; SourceTransactionId=[string]$source.id }
    if ($PSBoundParameters.ContainsKey('RequestId')) { $beginArgs.RequestId = $RequestId }
    if ($PSBoundParameters.ContainsKey('TargetUserSid')) { $beginArgs.TargetUserSid = $TargetUserSid }
    if ($PSBoundParameters.ContainsKey('ConfirmedRisk')) { $beginArgs.ConfirmedRisk = $ConfirmedRisk }
    $rollbackTransaction = Begin-JournalTransaction @beginArgs
    Set-JournalTransactionState -TransactionId $source.id -State RollingBack -HasChanges $true
    Set-JournalTransactionState -TransactionId $rollbackTransaction.id -State RollingBack

    $results = @()
    $recordOps = @($source.ops)
    for ($i = $recordOps.Count - 1; $i -ge 0; $i--) {
        $rec = $recordOps[$i]
        if (($rec.PSObject.Properties['skipped'] -and [bool]$rec.skipped) -or [string]$rec.status -eq 'Skipped') { continue }
        $startedAt = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        $provider = if ($rec.PSObject.Properties['provider']) { [string]$rec.provider } else { [string]$rec.type }
        $def = $null
        if ($provider -in @('command','powercfg')) { $def = Get-RollbackDefinition -OpRecord $rec -Module $Module }

        if (Test-OperationNothingToUndo -Record $rec -Provider $provider) {
            # 该操作没有留下任何可还原的内容（未写入过，或记录里既无快照也无后置状态）。
            # 详见 Test-OperationNothingToUndo：把这种情况记成“回滚失败”会让模块永久不可用。
            $undo = @{ ok=$true; detail='该操作没有留下需要还原的内容（未写入或未记录改动），无需还原' }
        } elseif ($provider -in @('command','powercfg') -and $null -eq $def) {
            $undo = @{ ok=$false; detail="找不到 operationId '$($rec.operationId)' 的已存回滚定义或当前目录定义，拒绝按位置猜测" }
        } else {
            switch ($provider) {
                'registry'       { $undo = Undo-RegistryOp -OpRecord $rec }
                'registryAppend' { $undo = Undo-RegistryOp -OpRecord $rec }
                'registryEach'   { $undo = Undo-RegistryEachOp -OpRecord $rec }
                'service'        { $undo = Undo-ServiceOp -OpRecord $rec }
                'task'           { $undo = Undo-TaskOp -OpRecord $rec }
                'command'        { $undo = Undo-CommandOp -OpRecord $rec -OpDef $def }
                'fsutil'         { $undo = Undo-FsutilOp -OpRecord $rec }
                'powercfg'       { $undo = Undo-PowerCfgOp -OpRecord $rec -OpDef $def }
                'powerplan'      { $undo = Undo-PowerPlanOp -OpRecord $rec }
                'dns'            { $undo = Undo-DnsOp -OpRecord $rec }
                'appxBackground' { $undo = Undo-AppxBackgroundOp -OpRecord $rec }
                # 动作型操作正常会在上面 Test-OperationNothingToUndo 处短路（它们不产生需要还原的记录，
                # 因此通常根本走不到这里）。这里补上分支是为了让 switch 对**所有受支持的类型**完整：
                # 万一哪天短路的判定变了，也不会掉进“未知类型”而报一次假失败。
                'restartExplorer' { $undo = @{ ok=$true; detail='重启资源管理器是动作型操作，没有原始状态需要还原' } }
                default          { $undo = @{ ok=$false; detail="未知类型: $provider" } }
            }
        }
        $completedAt = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        $status = if ([bool]$undo.ok) { 'Reverted' } else { 'RollbackFailed' }
        $errorText = if ([bool]$undo.ok) { $null } else { [string]$undo.detail }
        $result = @{ ok=[bool]$undo.ok; operationId=[string]$rec.operationId; type=$provider; target=[string]$rec.target; detail=[string]$undo.detail }

        Commit-JournalOperation -TransactionId $rollbackTransaction.id -OperationId ([string]$rec.operationId) -Provider $provider `
            -Target ([string]$rec.target) -Before $rec.after -After $rec.before -Status $status -Error $errorText `
            -Detail ([string]$undo.detail) -StartedAt $startedAt -CompletedAt $completedAt -Rollback $rec.rollback | Out-Null
        Commit-JournalOperation -TransactionId $source.id -OperationId ([string]$rec.operationId) -Provider $provider `
            -Target ([string]$rec.target) -Before $rec.before -After $rec.after -Status $status -Error $errorText `
            -Detail ([string]$undo.detail) -StartedAt ([string]$rec.startedAt) -CompletedAt $completedAt `
            -Rollback $rec.rollback -Skipped:([bool]$rec.skipped) | Out-Null
        $results += $result
    }

    $rollbackOk = @($results | Where-Object { -not $_.ok }).Count -eq 0
    if ($rollbackOk) {
        Set-JournalTransactionState -TransactionId $rollbackTransaction.id -State Reverted -HasChanges $false
        Set-JournalTransactionState -TransactionId $source.id -State Reverted -HasChanges $true
    } else {
        Set-JournalTransactionState -TransactionId $rollbackTransaction.id -State RecoveryRequired -HasChanges $true
        Set-JournalTransactionState -TransactionId $source.id -State RecoveryRequired -HasChanges $true
    }
    return @{ Ok=$rollbackOk; Results=$results; Detail=''; TransactionId=$rollbackTransaction.id; SourceTransactionId=$source.id; State=$(if ($rollbackOk) {'Reverted'} else {'RecoveryRequired'}) }
}

function Invoke-ModuleRollback {
    <#
    .SYNOPSIS
        兼容入口：回滚该模块最近一条未还原 Apply 事务。
    .NOTES
        新 UI 的历史页使用 Invoke-TransactionRollback 直接指定事务 ID；此函数继续供 TUI 与旧调用方使用。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Module,
        [string]$RequestId,
        [string]$TargetUserSid,
        $ConfirmedRisk
    )
    $lastApply = Get-ModuleLastApply -ModuleId $Module.id
    if ($null -eq $lastApply) {
        return @{ Ok=$false; Results=@(); Detail='账本中没有该模块的未还原 Apply 记录' }
    }

    $args = @{ Module=$Module; SourceTransactionId=[string]$lastApply.id }
    if ($PSBoundParameters.ContainsKey('RequestId')) { $args.RequestId = $RequestId }
    if ($PSBoundParameters.ContainsKey('TargetUserSid')) { $args.TargetUserSid = $TargetUserSid }
    if ($PSBoundParameters.ContainsKey('ConfirmedRisk')) { $args.ConfirmedRisk = $ConfirmedRisk }
    return Invoke-TransactionRollback @args
}

Export-ModuleMember -Function Invoke-ModuleApply, Invoke-ModuleRollback, Invoke-TransactionRollback, Invoke-ModuleOps,
    Invoke-DnsOp, Invoke-AppxBackgroundOp, Get-PowerCfgValues,
    Test-RegistryOpReversible, Test-ModuleReversible, Test-OperationSnapshotMissing,
    Select-DnsServerAddressesByFamily, Get-DnsAddressFamilyValue,
    Get-OperationResultProperty, Test-OperationNothingToUndo, Test-TaskPermissionDenied, Resolve-TaskFailureDisposition,
    Test-PowerSchemeExists, Get-PowerPlanFilePath, Get-PowerSchemeFriendlyName, Test-ExplorerAutoRestartEnabled
