# RestorePoint.psm1 - 系统还原点（Checkpoint-Computer / WMI SystemRestore 同一子系统）
#
# 设计原则：绝不谎报“安全网可用”。
# 早期实现看到 WMI SystemRestore 类存在就认为系统保护已开启，从而跳过启用步骤，
# 并在组策略禁用系统还原的机器上报告“已开启”——用户会以为有还原点可用，实际没有。
# 现在先做可判定的检查（组策略 / 服务 / 卷影存储），再尝试启用，最后用系统状态验证。

function Get-SystemRestoreState {
    <#
    .SYNOPSIS
        系统还原能力的可判定状态，用于诚实上报而不是猜测。
    .OUTPUTS
        Supported    : Checkpoint-Computer 命令是否存在
        PolicyDisabled: 组策略是否禁用系统还原（DisableSR = 1）
        ProtectionEnabled : 系统盘是否已启用系统保护
        ShadowStoragePresent : 是否存在卷影副本存储（没有它就无法创建还原点）
        ServiceStartType : SDRSVC 启动类型
        IsAdministrator : 只有管理员才能做完整判定与启用操作
        Reason       : 面向用户的原因说明
    #>
    [CmdletBinding()]
    param()

    $supported = $null -ne (Get-Command Checkpoint-Computer -ErrorAction SilentlyContinue)
    $isAdmin = [bool](Test-IsAdmin)

    $policyKey = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore'
    $disableSr = $null
    try {
        $disableSr = (Get-ItemProperty -Path $policyKey -Name 'DisableSR' -ErrorAction SilentlyContinue).DisableSR
    } catch { }
    $policyDisabled = ($null -ne $disableSr) -and ([int]$disableSr -eq 1)

    $protectionEnabled = $null
    $shadowStorage = $null
    $serviceStartType = $null
    $reason = ''

    $sdrsvc = Get-Service -Name 'SDRSVC' -ErrorAction SilentlyContinue
    if ($sdrsvc) { $serviceStartType = [string]$sdrsvc.StartType }

    if ($policyDisabled) {
        $protectionEnabled = $false
        $shadowStorage = $false
        $reason = '系统还原被组策略禁用（DisableSR=1），在移除该策略前无法创建还原点。'
    } elseif (-not $isAdmin) {
        # 非管理员无法读取卷影存储与保护状态；如实返回未知，而不是假定可用。
        $reason = '需要管理员权限才能确认系统保护状态。'
    } else {
        try {
            $storage = & vssadmin list shadowstorage 2>&1 | Out-String
            # 本地化输出无法靠关键字判断，因此用“是否列出卷”来判定：无存储时该命令不输出卷条目。
            $shadowStorage = ($storage -notmatch '找不到满足查询的项目' -and
                $storage -notmatch 'No items found' -and
                $storage -match '[A-Za-z]:\\')
        } catch {
            $shadowStorage = $false
        }

        try {
            $points = @(Get-ComputerRestorePoint -ErrorAction Stop)
            # 能查询到记录点通常意味着保护与存储都可用；没有记录点则只能依据存储状态推断。
            $protectionEnabled = if ($points.Count -gt 0) { $true } else { [bool]$shadowStorage }
        } catch {
            $protectionEnabled = $false
        }

        if (-not $protectionEnabled) {
            $reason = if ($shadowStorage) {
                '系统保护尚未在任何卷上启用。'
            } else {
                '系统中没有卷影副本存储，系统还原实际上不可用（常见于被优化工具精简过的系统）。'
            }
        }
    }

    return [pscustomobject]@{
        Supported             = $supported
        PolicyDisabled        = $policyDisabled
        ProtectionEnabled     = $protectionEnabled
        ShadowStoragePresent  = $shadowStorage
        ServiceStartType      = $serviceStartType
        IsAdministrator       = $isAdmin
        Reason                = $reason
    }
}

function Test-SystemRestoreEnabled {
    <#
    .SYNOPSIS
        系统还原当前是否真的可以创建还原点。
    .NOTES
        返回 $false 表示不可用；无法判定时也返回 $false（宁可保守，不可谎报可用）。
    #>
    [CmdletBinding()]
    param()

    $state = Get-SystemRestoreState
    if (-not $state.Supported) { return $false }
    if ($state.PolicyDisabled) { return $false }
    if ($null -eq $state.ProtectionEnabled) { return $false }
    return [bool]$state.ProtectionEnabled
}

function New-ToolRestorePoint {
    <#
    .SYNOPSIS
        创建系统还原点；失败时给出可操作的原因。
    .NOTES
        不会移除系统还原相关的组策略——那属于用户的机器策略决定，工具只如实报告。
    #>
    [CmdletBinding()]
    param([string]$Description = 'BaiWindowsTools 批量优化前自动创建')

    $state = Get-SystemRestoreState
    if (-not $state.Supported) {
        return @{ Ok = $false; Detail = '本机不存在 Checkpoint-Computer 命令，系统还原组件不可用。'; State = $state }
    }
    if ($state.PolicyDisabled) {
        return @{
            Ok = $false
            Detail = '系统还原被组策略禁用（HKLM\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore 中 DisableSR=1）。工具不会擅自修改该策略；如需使用系统还原，请手动删除该值后重试。'
            State = $state
        }
    }

    # 尝试启用系统保护（幂等；已启用时无副作用）。非管理员会失败，此时如实上报。
    if (-not $state.ProtectionEnabled) {
        try {
            Enable-ComputerRestore -Drive "$env:SystemDrive\" -ErrorAction Stop
        } catch {
            return @{
                Ok = $false
                Detail = ('无法启用系统保护：' + $_.Exception.Message)
                State = $state
            }
        }
    }

    # 去除 24 小时频率限制（仅影响本次创建，原值会被记录并恢复）
    $freqPath = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
    $freqBefore = $null
    $freqFound = $false
    try {
        $freqBefore = (Get-ItemProperty -Path $freqPath -Name 'SystemRestorePointCreationFrequency' -ErrorAction Stop).SystemRestorePointCreationFrequency
        $freqFound = $true
    } catch { }
    try {
        Set-ItemProperty -Path $freqPath -Name 'SystemRestorePointCreationFrequency' -Value 0 -Type DWord -ErrorAction Stop
    } catch { }

    $ok = $false
    $detail = ''
    try {
        Checkpoint-Computer -Description $Description -RestorePointType MODIFY_SETTINGS -ErrorAction Stop
        $ok = $true
        $detail = '已创建'
    } catch {
        $detail = $_.Exception.Message
    }

    if ($ok) {
        # 用系统自身的记录验证，而不是相信命令没有抛异常。
        try {
            $rp = Get-ComputerRestorePoint -ErrorAction Stop | Sort-Object CreationTime -Descending | Select-Object -First 1
            if ($rp) { $detail = "已创建: $($rp.Description) @ $($rp.CreationTime)" }
        } catch { }
    } elseif ($detail -match '无法启动该服务|cannot be started') {
        $detail = '系统还原无法启动所需服务，通常表示系统中不存在卷影副本存储或系统保护未启用；本机可能已通过优化工具精简掉系统还原组件。'
    }

    # 恢复频率限制原值
    try {
        if ($freqFound) {
            Set-ItemProperty -Path $freqPath -Name 'SystemRestorePointCreationFrequency' -Value $freqBefore -Type DWord
        } else {
            Remove-ItemProperty -Path $freqPath -Name 'SystemRestorePointCreationFrequency' -ErrorAction SilentlyContinue
        }
    } catch { }

    return @{
        Ok = $ok
        Detail = $detail
        State = Get-SystemRestoreState
    }
}

Export-ModuleMember -Function New-ToolRestorePoint, Test-SystemRestoreEnabled, Get-SystemRestoreState
