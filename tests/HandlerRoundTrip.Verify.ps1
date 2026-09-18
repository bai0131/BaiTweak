#Requires -Version 5.1
<#
.SYNOPSIS
    真机往返核验：对指定模块执行真实的 Apply -> Rollback，并逐操作比对系统实际状态是否复原。

.DESCRIPTION
    这是唯一能证明“非注册表操作也能精确回滚”的手段。单元测试用的是桩，无法覆盖真实的服务、
    计划任务、电源、fsutil 与网卡。本脚本：

      1. 用与引擎相同的方式读取每个操作的**当前真实值**（pre）；
      2. 通过提权执行服务跑一次真实的 Apply + Rollback（`--engine-cycle`）；
      3. 再次读取同样的值（post）；
      4. 逐操作比对 pre/post，并核对账本状态（Apply 成功、回滚事务 Reverted、源事务已还原、
         不留下待回滚记录）。

    只读取状态，不改动系统；所有改动都由引擎完成，并由引擎自己的账本负责还原。

.NOTES
    比对的是“工具负责的那部分状态”。例如 DHCP 下发的 DNS 服务器不是工具改的，因此 DNS 只比对
    静态配置（注册表 NameServer），实际生效的服务器仅作为信息打印。

    若某模块在本机没有对应对象（AppX 模式没匹配到包、任务夹为空、服务不存在），pre 与 post 必然
    相等，但那属于空转而非复原证据。这种情况会在结论里单独列为 vacuousModules，绝不当作通过。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tests\HandlerRoundTrip.Verify.ps1 -ModuleId SVC-03,TSK-05,PWR-02

.EXAMPLE
    # 交互式模块的选项经文件传入，形状与引擎的 --options-file 一致
    powershell -NoProfile -ExecutionPolicy Bypass -File tests\HandlerRoundTrip.Verify.ps1 -ModuleId NET-01,APP-01 `
        -OptionsFile logs\sweep-options.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$ModuleId,
    # operationId -> 选项对象（交互式模块用），例如 @{ 'NET-01.op01' = @{ nicIndex = 17; servers = @('1.1.1.1'); dhcp = $false } }
    [hashtable]$Option = @{},
    # 交互式选项的 JSON 文件，形状与引擎的 --options-file 完全一致：{ "<operationId>": { ... } }。
    # 选项只能经文件传入：-File 调用既不允许重复参数，逗号拼接又会把 JSON 里的逗号一起拆开。
    [string]$OptionsFile = '',
    # 不自动确认高风险模块：用来验证“未确认风险时被拒绝”这条路径。
    [switch]$NoRiskConfirm,
    [string]$ReportPath = ''
)

$ErrorActionPreference = 'Stop'

# 经 -File 调用时参数是字符串，'a,b' 会作为单个元素传进来；两种写法都要能用。
$ModuleId = @($ModuleId | ForEach-Object { $_ -split ',' } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
    ForEach-Object { $_.Trim() })

if (-not [string]::IsNullOrWhiteSpace($OptionsFile)) {
    if (-not (Test-Path -LiteralPath $OptionsFile)) { throw "选项文件不存在：$OptionsFile" }
    $loadedOptions = Get-Content -LiteralPath $OptionsFile -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($property in $loadedOptions.PSObject.Properties) {
        $Option[$property.Name] = $property.Value
    }
}

$root = Split-Path -Parent $PSScriptRoot
$appPath = Join-Path $root 'publish\app\BaiWindowsTools.App.exe'
$catalogPath = Join-Path $root 'config\modules.json'
$stateDir = Join-Path $root 'state'
if ([string]::IsNullOrEmpty($ReportPath)) { $ReportPath = Join-Path $root 'logs\handler-roundtrip.log' }

Import-Module (Join-Path $root 'lib\Journal.psm1') -Force -DisableNameChecking
Import-Module (Join-Path $root 'lib\Executor.psm1') -Force -DisableNameChecking

# 只读用途：账本已存在（schemaVersion 2，不会触发迁移），这里只是让 Journal 模块解析出路径，
# 以便用引擎自己的判定函数核对“往返结束后没有残留的未还原记录”。
Initialize-Journal -StateDir $stateDir | Out-Null

$script:Report = New-Object System.Collections.Generic.List[string]
$script:Failures = New-Object System.Collections.Generic.List[string]
# 「本机没有可核验对象」的模块：既不算失败，也不能算通过，必须在结论里单独点出来。
$script:VacuousModules = New-Object System.Collections.Generic.List[string]

# 各读取器用来表示「本机不存在该对象」的取值——此时 pre/post 相等并不能证明复原正确。
$NoObjectStates = @('no-packages', 'no-tasks', 'no-subkeys', 'no-selection',
    'adapter-missing', 'no-nic-index', 'missing', 'unverifiable')

function Write-Report([string]$Line) {
    $script:Report.Add($Line)
    Write-Host $Line
}

function Add-Failure([string]$Message) {
    $script:Failures.Add($Message)
    Write-Report "FAIL: $Message"
}

function Short-Id($Value) {
    $text = [string]$Value
    if ([string]::IsNullOrEmpty($text)) { return '?' }
    return $text.Substring(0, [Math]::Min(8, $text.Length))
}

# ---------- 状态读取（全部只读） ----------

function Get-FsutilValue([string]$Name) {
    $output = fsutil behavior query $Name 2>&1 | Out-String
    if ($output -match '(?:=|:)\s*(\d+)') { return $Matches[1] }
    return "unreadable($($output.Trim()))"
}

function Get-ServiceState([string]$Name) {
    $startPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$Name"
    $start = (Get-ItemProperty -Path $startPath -Name Start -ErrorAction SilentlyContinue).Start
    if ($null -eq $start) { return 'missing' }
    $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
    $status = if ($svc) { [string]$svc.Status } else { 'unknown' }
    return "Start=$start;Status=$status"
}

function Get-TaskStates($Op) {
    $tasks = @(Get-ScheduledTask -TaskPath $Op.path -ErrorAction SilentlyContinue)
    if ($Op.task) { $tasks = @($tasks | Where-Object { $_.TaskName -eq $Op.task }) }
    if ($tasks.Count -eq 0) { return 'no-tasks' }
    return (@($tasks | ForEach-Object { "$($_.TaskName)=$($_.State)" } | Sort-Object) -join ';')
}

function Get-PowerPlanSet {
    <#
        从**注册表**枚举电源方案，而不是 powercfg /list。
        实测 powercfg /list 很不可靠：本机注册表里有 16 个方案，/list 只列出 3 个，连系统自带的
        “高性能”都不显示。用它比对“方案集合有没有变”是半盲的——被创建的计划根本不在其中，
        于是“没变化”会假性通过。注册表才是权威来源。
    #>
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes'
    $ids = @(Get-ChildItem $root -ErrorAction SilentlyContinue | Select-Object -ExpandProperty PSChildName)
    return (@($ids | ForEach-Object { $_.ToLowerInvariant() } | Sort-Object -Unique) -join ',')
}

function Get-ActivePowerPlan {
    $out = powercfg /getactivescheme 2>&1 | Out-String
    if ($out -match '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') {
        return $Matches[1].ToLowerInvariant()
    }
    return 'unknown'
}

function Get-DnsStaticConfig($Op) {
    # 只比对工具负责的部分：静态 DNS 配置。DHCP 下发的服务器由路由器决定，不是工具的状态。
    if ($null -eq $Op.nicIndex) { return 'no-nic-index' }
    try { $nic = Get-NetAdapter -InterfaceIndex $Op.nicIndex -ErrorAction Stop } catch { return 'adapter-missing' }
    $guid = ([string]$nic.InterfaceGuid).Trim('{}')
    $v4 = [string](Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{$guid}" -Name NameServer -ErrorAction SilentlyContinue).NameServer
    $v6 = [string](Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{$guid}" -Name NameServer -ErrorAction SilentlyContinue).NameServer
    return "staticV4=[$v4];staticV6=[$v6]"
}

function Get-RegistryState([string]$Path, [string]$Name) {
    $key = Get-Item -Path $Path -ErrorAction SilentlyContinue
    if (-not $key) { return 'key=absent' }
    # 目录里用 (default) 表示键的默认值；在 GetValueNames 层面它的名字是空字符串。
    $apiName = if ($Name -eq '(default)') { '' } else { $Name }
    if (@($key.GetValueNames()) -notcontains $apiName) { return 'value=absent' }
    $data = $key.GetValue($apiName, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $kind = $key.GetValueKind($apiName)
    return "value=$data;kind=$kind"
}

function Get-AppxOpContext($Op, [hashtable]$OptionTable) {
    <#
        把一个 appxBackground 操作解析成具体的 *PackageFamilyName* 集合——注册表键就是按它命名的。
        交互式操作（APP-01）取用户传的 PackageNames；模式声明（APP-02）按引擎同样的方式展开
        patterns。必须在 Apply 之前算好并在前后复用，因为模式匹配到的包不会因为本次操作而改变。
    #>
    $opId = [string]$Op.operationId
    $names = @()
    if ($OptionTable.ContainsKey($opId)) {
        $names = @($OptionTable[$opId].PackageNames)
    } elseif ($Op.patterns) {
        foreach ($pattern in @($Op.patterns)) {
            $names += @(Get-AppxPackage -Name $pattern -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
        }
        $names = @($names | Sort-Object -Unique)
    }

    $families = @()
    foreach ($name in $names) {
        $families += @(Get-AppxPackage -Name $name -ErrorAction SilentlyContinue | ForEach-Object { $_.PackageFamilyName })
    }
    return @($families | Where-Object { $_ } | Sort-Object -Unique)
}

function Get-OpState($Op, [hashtable]$OptionTable, $Context = $null) {
    <#
        按操作类型读取“工具负责的那部分状态”，返回可比较的字符串。
        与执行器使用同一套语义，因此 pre/post 用的是同一把尺子。
    #>
    switch ([string]$Op.type) {
        'registry' {
            $state = Get-RegistryState -Path $Op.path -Name $Op.name
            # 声明了 rollbackRemoveKey 的操作：连「那个键还在不在」一起比对。否则回滚没删掉
            # 本次新建的键时，pre/post 会因为只比了值而看不出差别（残留不会被发现）。
            if (-not [string]::IsNullOrWhiteSpace([string]$Op.rollbackRemoveKey)) {
                $cleanupKey = [string]$Op.rollbackRemoveKey
                $state += ';cleanupKey=' + $(if (Test-Path -LiteralPath $cleanupKey) { 'present' } else { 'absent' })
            }
            return $state
        }
        'registryAppend' { return (Get-RegistryState -Path $Op.path -Name $Op.name) }
        'registryEach' {
            $parts = @()
            foreach ($key in @(Get-ChildItem -Path $Op.root -ErrorAction SilentlyContinue)) {
                foreach ($value in @($Op.values)) {
                    $parts += "$($key.PSChildName)/$($value.name)=" + (Get-RegistryState -Path $key.PSPath -Name $value.name)
                }
            }
            return $(if ($parts.Count -eq 0) { 'no-subkeys' } else { ($parts | Sort-Object) -join ';' })
        }
        'service' { return (Get-ServiceState -Name $Op.name) }
        'task' { return (Get-TaskStates -Op $Op) }
        'fsutil' { return "value=$(Get-FsutilValue -Name $Op.name)" }
        'powercfg' {
            $values = Get-PowerCfgValues -Op $Op
            return "ac=$($values.ac);dc=$($values.dc)"
        }
        'powerplan' { return "active=$(Get-ActivePowerPlan);plans=$(Get-PowerPlanSet)" }
        'dns' {
            $nicIndex = if ($OptionTable.ContainsKey([string]$Op.operationId)) {
                $OptionTable[[string]$Op.operationId].nicIndex
            } else { $null }
            $probe = [pscustomobject]@{ nicIndex = $nicIndex }
            return (Get-DnsStaticConfig -Op $probe)
        }
        'appxBackground' {
            # 用调用方预先固定下来的包集合（$Context）：模式声明（APP-02）必须先解析成真实包，
            # 而且 Apply 前后必须是同一组包，否则比对没有意义（曾被解析成空集合而“假通过”）。
            # 注意：空集合经函数返回会被展开成 $null，而 @($null).Count 等于 1（不是 0）。
            # 必须先按真值过滤，否则会拿一个空包名去拼注册表路径，产出看似有内容、实则空转的比对。
            $families = @($Context | Where-Object { $_ })
            if ($families.Count -eq 0) { return 'no-packages' }
            $parts = @()
            foreach ($family in $families) {
                $path = "HKCU:\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\$family"
                $parts += "$family/Disabled=" + (Get-RegistryState -Path $path -Name 'Disabled')
                $parts += "$family/DisabledByUser=" + (Get-RegistryState -Path $path -Name 'DisabledByUser')
            }
            return (($parts | Sort-Object) -join ';')
        }
        default { return 'unverifiable' }
    }
}

function Get-TransactionIds {
    $journalPath = Join-Path $stateDir 'journal.json'
    if (-not (Test-Path -LiteralPath $journalPath)) { return @() }
    $doc = Get-Content -LiteralPath $journalPath -Raw -Encoding UTF8 | ConvertFrom-Json
    return @($doc.transactions | ForEach-Object { [string]$_.id })
}

function Get-Transaction([string]$Id) {
    $journalPath = Join-Path $stateDir 'journal.json'
    $doc = Get-Content -LiteralPath $journalPath -Raw -Encoding UTF8 | ConvertFrom-Json
    return $doc.transactions | Where-Object { [string]$_.id -eq $Id } | Select-Object -First 1
}

# ---------- 主流程 ----------

if (-not (Test-Path -LiteralPath $appPath)) { throw "找不到桌面应用：$appPath（先运行 installer\build-installer.ps1 或 dotnet publish）" }

$catalog = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
$overallOk = $true

foreach ($id in $ModuleId) {
    Write-Report ''
    Write-Report ('=' * 78)
    Write-Report "模块 $id"
    Write-Report ('=' * 78)

    $module = $catalog.modules | Where-Object { $_.id -eq $id } | Select-Object -First 1
    if (-not $module) {
        Add-Failure "目录中不存在模块 $id"
        $overallOk = $false
        continue
    }

    Write-Report "risk=$($module.risk) needConfirm=$([bool]$module.needConfirm) locked=$([bool]$module.locked) readOnly=$([bool]$module.readOnly)"

    # 0) 先在 Apply 之前把需要固定的上下文算出来（AppX 的包集合按模式解析），
    #    并让 pre/post 用同一份集合比对。
    $context = @{}
    foreach ($op in @($module.ops)) {
        if ([string]$op.type -eq 'appxBackground') {
            $context[[string]$op.operationId] = @(Get-AppxOpContext -Op $op -OptionTable $Option | Where-Object { $_ })
            Write-Report ("  包集合 {0}: {1}" -f $op.operationId,
                $(if ($context[[string]$op.operationId].Count -eq 0) { '(空)' } else { ($context[[string]$op.operationId] -join ', ') }))
        }
    }

    # 1) pre 状态
    $pre = @{}
    foreach ($op in @($module.ops)) {
        $pre[[string]$op.operationId] = Get-OpState -Op $op -OptionTable $Option -Context $context[[string]$op.operationId]
        Write-Report ("  pre  {0,-14} {1}" -f $op.operationId, $pre[[string]$op.operationId])
    }

    # 本机没有对应对象时（包没匹配到、任务夹为空、服务不存在、网卡不在），pre 与 post 必然“相等”，
    # 但那是空转而不是复原证据。必须显式说明，否则一次什么都没比对的运行会被读成通过。
    $verifiableOps = @($module.ops | Where-Object { $NoObjectStates -notcontains [string]$pre[[string]$_.operationId] })
    if ($verifiableOps.Count -eq 0) {
        Write-Report '  ⚠ 本机没有该模块可核验的对象：全部操作都无对应对象，本次不构成复原证据'
        $script:VacuousModules.Add($id)
    } elseif ($verifiableOps.Count -lt @($module.ops).Count) {
        Write-Report ("  ⚠ 有 {0} 个操作在本机无对应对象，未参与核验" -f (@($module.ops).Count - $verifiableOps.Count))
    }

    $idsBefore = Get-TransactionIds

    # 2) 真实 Apply + Rollback，经提权执行服务（本机 UAC 设置为静默提权，不会弹窗）
    $cycleArgs = @('--engine-cycle', $id)
    if ($module.needConfirm -and -not $NoRiskConfirm) { $cycleArgs += '--risk' }

    # 选项经文件传入，不能走命令行：它们是 JSON 对象，内联时引号会被命令行解析吃掉
    # （实测确实如此，应用会如实报“JSON 无效”而拒绝执行）。这与引擎接口、
    # 执行服务的既有做法一致。
    $optionFile = $null
    if ($Option.Count -gt 0) {
        $optionFile = Join-Path $env:TEMP ("bwt-options-" + [guid]::NewGuid().ToString('N') + '.json')
        $payload = @{}
        foreach ($key in $Option.Keys) { $payload[$key] = $Option[$key] }
        $payload | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $optionFile -Encoding UTF8
        $cycleArgs += @('--options-file', $optionFile)
        Write-Report "  选项文件: $optionFile"
        foreach ($key in $Option.Keys) { Write-Report "    $key = $($Option[$key] | ConvertTo-Json -Depth 8 -Compress)" }
    }

    Write-Report "  运行: BaiWindowsTools.App.exe $($cycleArgs -join ' ')"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $appPath @cycleArgs | Out-Null
    $exitCode = $LASTEXITCODE
    $sw.Stop()
    Write-Report "  --engine-cycle 退出码=$exitCode 耗时=$([int]$sw.Elapsed.TotalSeconds)s"

    $cycleLog = Join-Path $root "logs\engine-cycle-$id.log"
    if (Test-Path -LiteralPath $cycleLog) {
        foreach ($line in @(Get-Content -LiteralPath $cycleLog -Encoding UTF8)) {
            if ($line -match '^(APPLY|ROLLBACK):|^\s+(message|errorCode)=|RESULT=') { Write-Report "    | $line" }
        }
    }

    if ($optionFile -and (Test-Path -LiteralPath $optionFile)) { Remove-Item -LiteralPath $optionFile -Force }

    # 状态需要一点时间落定（服务启动、计划任务重新启用、DHCP 重新下发）
    Start-Sleep -Seconds 2

    # 3) post 状态与逐操作比对
    $newIds = @(Get-TransactionIds | Where-Object { $idsBefore -notcontains $_ })
    Write-Report "  新增事务: $($newIds.Count)"

    # 有一种“合法地无需回滚”的情形：Apply 成功但在这台机器上什么都没改
    # （例如 TSK-05 的两个目标任务本来就已经禁用），账本因此记 hasChanges=false，
    # Get-ModuleLastApply 按设计查不到“未还原记录”，回滚会如实回一句“账本中没有该模块的未还原 Apply 记录”。
    # 这既不是往返失败，也不代表状态没复原，必须与真正的失败区分开。
    $applyTx = @($newIds | ForEach-Object { Get-Transaction -Id $_ } |
        Where-Object { [string]$_.action -eq 'apply' }) | Select-Object -First 1
    $noOpApply = ($null -ne $applyTx -and [string]$applyTx.state -eq 'Applied' -and -not [bool]$applyTx.hasChanges)
    if ($noOpApply) {
        Write-Report '  本次 Apply 没有改动任何东西（hasChanges=false），按设计没有可回滚的记录'
    }

    if ($exitCode -ne 0 -and -not $noOpApply) {
        Add-Failure "$id 往返未能完成（退出码 $exitCode）"
        $overallOk = $false
    }
    foreach ($op in @($module.ops)) {
        $opId = [string]$op.operationId
        $post = Get-OpState -Op $op -OptionTable $Option -Context $context[[string]$op.operationId]
        if ($pre[$opId] -eq $post) {
            Write-Report ("  OK   {0,-14} 已复原: {1}" -f $opId, $post)
        } else {
            Write-Report ("  DIFF {0,-14}" -f $opId)
            Write-Report ("       pre : {0}" -f $pre[$opId])
            Write-Report ("       post: {0}" -f $post)
            Add-Failure "$id/$opId 状态未复原"
            $overallOk = $false
        }
    }

    # 4) 账本核对：回滚事务必须存在并成功，且该模块不留下“未还原”的记录
    if ($noOpApply -and -not @($newIds | ForEach-Object { Get-Transaction -Id $_ } | Where-Object { [string]$_.action -eq 'rollback' })) {
        Write-Report '  账本：本次没有回滚事务（Apply 无改动，无需回滚）'
    }
    foreach ($txId in $newIds) {
        $tx = Get-Transaction -Id $txId
        Write-Report "  事务 $(Short-Id $txId) action=$($tx.action) state=$($tx.state) reverted=$($tx.reverted) hasChanges=$($tx.hasChanges)"
        foreach ($opRecord in @($tx.ops)) {
            Write-Report ("      {0,-22} {1,-9} {2}" -f $opRecord.operationId, $opRecord.status, $opRecord.detail)
        }
        if ([string]$tx.action -eq 'rollback' -and [string]$tx.state -ne 'Reverted') {
            Add-Failure "$id 的回滚事务状态是 $($tx.state)，期望 Reverted"
            $overallOk = $false
        }
    }

    # 注意 @($null) 在 PowerShell 里是“含一个 $null 元素的数组”，必须先过滤掉空值再判数量。
    $stillActive = @(Get-ModuleLastApply -ModuleId $id | Where-Object { $null -ne $_ })
    if ($stillActive.Count -gt 0) {
        Add-Failure "$id 在往返结束后仍有未还原的 Apply 记录（事务 $(Short-Id $stillActive[0].id) state=$($stillActive[0].state)），该模块将无法再次 Apply"
        $overallOk = $false
    } else {
        Write-Report "  账本：该模块没有残留的未还原记录（可以再次 Apply）"
    }
}

$header = @(
    "HandlerRoundTrip 真机往返核验",
    "time=$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')",
    "modules=$($ModuleId -join ',')",
    "result=$(if ($overallOk) { 'OK' } else { 'FAILED' })",
    "failures=$($script:Failures.Count)",
    "vacuousModules=$($script:VacuousModules.Count) $($script:VacuousModules -join ',')",
    ''
)
foreach ($failure in $script:Failures) { $header += "failure: $failure" }

New-Item -ItemType Directory -Path (Split-Path -Parent $ReportPath) -Force | Out-Null
($header + $script:Report) | Set-Content -LiteralPath $ReportPath -Encoding UTF8

Write-Host ''
if ($script:VacuousModules.Count -gt 0) {
    Write-Host "注意：以下模块在本机没有可核验对象，本次未验证：$($script:VacuousModules -join ', ')" -ForegroundColor Yellow
}
if ($overallOk) {
    Write-Host 'RESULT=OK 所有操作均已精确复原' -ForegroundColor Green
} else {
    Write-Host "RESULT=FAILED 共 $($script:Failures.Count) 项未通过" -ForegroundColor Red
}
Write-Host "报告: $ReportPath"

exit $(if ($overallOk) { 0 } else { 1 })
