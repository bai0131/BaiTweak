# EngineApi.psm1 - 执行服务使用的只读查询实现
#
# 设计原则：状态判定只在这里实现一次。桌面界面与执行服务都通过这套函数获取系统现状，
# 避免 C# 侧再实现一套判断而与引擎产生偏差。
#
# 本模块只读取系统，不修改任何设置。

function Get-RestorePointState {
    <#
    .SYNOPSIS
        还原点能力的诚实状态：available / enabled / policyDisabled / lastRestorePoint。
    .NOTES
        判定委托给 RestorePoint.psm1，避免出现“界面说已开启、实际无法创建”的假象。
        未知一律上报为未知，绝不猜测为可用。
    #>
    [CmdletBinding()]
    param()

    if (-not (Get-Command Get-SystemRestoreState -ErrorAction SilentlyContinue)) {
        throw 'Get-RestorePointState 依赖 lib\RestorePoint.psm1；请在导入 EngineApi 之前先导入该模块。'
    }

    $state = Get-SystemRestoreState
    $last = $null
    $detail = [string]$state.Reason

    if ($state.IsAdministrator -and $state.Supported) {
        try {
            $latest = Get-ComputerRestorePoint -ErrorAction Stop |
                Sort-Object CreationTime -Descending | Select-Object -First 1
            if ($latest) {
                $last = [ordered]@{
                    description = [string]$latest.Description
                    createdAt   = [string]$latest.CreationTime
                    sequence    = [int]$latest.SequenceNumber
                }
            } elseif (-not $detail) {
                $detail = '未找到已有还原点。'
            }
        } catch {
            if (-not $detail) { $detail = '无法查询已有还原点：' + $_.Exception.Message }
        }
    }

    return [ordered]@{
        available           = [bool]$state.Supported
        enabled             = $state.ProtectionEnabled
        policyDisabled      = [bool]$state.PolicyDisabled
        shadowStoragePresent = $state.ShadowStoragePresent
        serviceStartType    = [string]$state.ServiceStartType
        isAdministrator     = [bool]$state.IsAdministrator
        lastRestorePoint    = $last
        detail              = $detail
    }
}

function Get-EngineStatus {
    <#
    .SYNOPSIS
        汇总引擎、账本、还原点与每个模块的当前状态（全部只读）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Modules,
        [Parameter(Mandatory)][string]$EngineVersion,
        [Parameter(Mandatory)][string]$CatalogVersion
    )

    $journal = @(Get-Journal)
    # 与回滚入口共用 Test-JournalApplyActive：被中断的 Apply 也算“尚未还原”，因此
    # activeApplies / recoveryRequired 报出来的每一条，界面都确实能按事务 ID 回滚。
    $active = @($journal | Where-Object { Test-JournalApplyActive -Transaction $_ })
    $recovery = @($journal | Where-Object {
        (Test-JournalApplyActive -Transaction $_) -and [string]$_.state -ne 'Applied'
    })

    $moduleStates = [ordered]@{}
    foreach ($module in $Modules) {
        $condition = Test-ModuleCondition -Module $module
        $status = 'Unknown'
        if ($condition.Ok) {
            $status = Get-ModuleStatus -Module $module
        } else {
            $status = 'Unsupported'
        }
        $moduleStates[$module.id] = [ordered]@{
            status        = $status
            locked        = [bool]$module.locked
            readOnly      = [bool]$module.readOnly
            needConfirm   = [bool]$module.needConfirm
            hasPending    = [bool](Get-ModuleLastApply -ModuleId $module.id)
            conditionMet  = [bool]$condition.Ok
            conditionNote = [string]$condition.Reason
        }
    }

    return [ordered]@{
        engineVersion   = $EngineVersion
        catalogVersion  = $CatalogVersion
        isAdministrator = [bool](Test-IsAdmin)
        journal         = [ordered]@{
            total            = $journal.Count
            activeApplies    = $active.Count
            recoveryRequired = $recovery.Count
            path             = [string](Get-JournalPath)
        }
        restorePoint    = Get-RestorePointState
        modules         = $moduleStates
    }
}

function Get-EngineDnsAdapters {
    <#
    .SYNOPSIS
        列出网卡及其当前 DNS 配置（只读），并附带目录中声明的 DNS 提供商。
    #>
    [CmdletBinding()]
    param($DnsOperation)

    $adapters = @()
    foreach ($nic in @(Get-NetAdapter -ErrorAction SilentlyContinue | Sort-Object InterfaceIndex)) {
        $dns = @(Get-DnsClientServerAddress -InterfaceIndex $nic.InterfaceIndex -ErrorAction SilentlyContinue)
        $guid = ([string]$nic.InterfaceGuid).Trim('{}')
        $v4Static = [string](Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{$guid}" `
                -Name NameServer -ErrorAction SilentlyContinue).NameServer
        $v6Static = [string](Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{$guid}" `
                -Name NameServer -ErrorAction SilentlyContinue).NameServer

        $adapters += [ordered]@{
            name           = [string]$nic.Name
            description    = [string]$nic.InterfaceDescription
            interfaceIndex = [int]$nic.InterfaceIndex
            status         = [string]$nic.Status
            isStaticDns    = (-not [string]::IsNullOrWhiteSpace($v4Static)) -or (-not [string]::IsNullOrWhiteSpace($v6Static))
            ipv4           = @($dns | Where-Object { $_.AddressFamily -eq 'IPv4' } | ForEach-Object { $_.ServerAddresses } | Where-Object { $_ })
            ipv6           = @($dns | Where-Object { $_.AddressFamily -eq 'IPv6' } | ForEach-Object { $_.ServerAddresses } | Where-Object { $_ })
        }
    }

    $providers = @()
    if ($DnsOperation -and $DnsOperation.providers) {
        foreach ($provider in @($DnsOperation.providers)) {
            $providers += [ordered]@{
                name    = [string]$provider.name
                servers = @($provider.servers)
            }
        }
    }

    return [ordered]@{
        adapters  = @($adapters)
        providers = @($providers)
    }
}

function Get-EngineAppxCandidates {
    <#
    .SYNOPSIS
        列出可作为“后台运行限制”处理对象的应用（只读）。
    #>
    [CmdletBinding()]
    param()

    $enumeration = Get-RemovableAppxCandidate -IncludePackageFamilyName
    $rows = foreach ($candidate in @($enumeration.candidates)) {
        $backgroundDisabled = $false
        if ($candidate.packageFamilyName) {
            $path = "HKCU:\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\$($candidate.packageFamilyName)"
            $value = (Get-ItemProperty -Path $path -Name 'Disabled' -ErrorAction SilentlyContinue).Disabled
            $backgroundDisabled = ($null -ne $value) -and ([int]$value -eq 1)
        }
        [ordered]@{
            name               = $candidate.name
            packageFamilyName  = [string]$candidate.packageFamilyName
            backgroundDisabled = $backgroundDisabled
        }
    }

    return [ordered]@{
        scope      = [string]$enumeration.scope
        total      = @($rows).Count
        candidates = @($rows)
    }
}

Export-ModuleMember -Function Get-RestorePointState, Get-EngineStatus, Get-EngineDnsAdapters, Get-EngineAppxCandidates
