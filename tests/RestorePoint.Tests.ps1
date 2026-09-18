#Requires -Version 5.1
# RestorePoint.Tests.ps1 - 系统还原点判定的诚实性测试
#
# 重点：绝不谎报“安全网可用”。本机若通过组策略禁用了系统还原，判定必须返回不可用，
# 而不是因为 WMI 类存在就报告已开启（这正是早期实现的真实缺陷）。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Admin.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\RestorePoint.psm1" -Force -DisableNameChecking

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

$state = Get-SystemRestoreState
Write-Host ("[INFO] PolicyDisabled={0} ProtectionEnabled={1} ShadowStorage={2} Admin={3}" -f `
        $state.PolicyDisabled, $state.ProtectionEnabled, $state.ShadowStoragePresent, $state.IsAdministrator)
Write-Host ("[INFO] Reason={0}" -f $state.Reason)

Assert-True ($state.PSObject.Properties.Name -contains 'Supported') '状态包含 Supported'
Assert-True ($state.PSObject.Properties.Name -contains 'PolicyDisabled') '状态包含 PolicyDisabled'
Assert-True ($state.PSObject.Properties.Name -contains 'ProtectionEnabled') '状态包含 ProtectionEnabled'
Assert-True ($state.PSObject.Properties.Name -contains 'ShadowStoragePresent') '状态包含 ShadowStoragePresent'
Assert-True ($state.PSObject.Properties.Name -contains 'Reason') '状态包含 Reason'

# 判定必须与“是否真的能创建还原点”一致，不能只看 WMI 类是否存在。
$enabled = Test-SystemRestoreEnabled
$expected = (-not $state.PolicyDisabled) -and ($state.ProtectionEnabled -eq $true)
Assert-True ($enabled -eq $expected) ('Test-SystemRestoreEnabled 与状态一致: ' + $enabled)

if ($state.PolicyDisabled) {
    Assert-True (-not $enabled) '组策略禁用系统还原时判定为不可用'
    Assert-True ($state.ProtectionEnabled -eq $false) '策略禁用时保护状态为关闭'
    Assert-True ($state.Reason -match '组策略') '原因说明指出组策略禁用'
} elseif (-not $state.IsAdministrator) {
    Assert-True (-not $enabled) '非管理员无法确认可用性时保守判定为不可用'
    Assert-True ($null -eq $state.ProtectionEnabled) '非管理员时保护状态为未知'
} else {
    Assert-True $true '本机可完整判定，跳过保守回退断言'
}

# 创建失败必须给出可操作的原因，而不是含糊的“无法开启”。
$result = New-ToolRestorePoint -Description 'BaiWindowsTools restore point policy test'
Write-Host ("[INFO] New-ToolRestorePoint Ok={0} Detail={1}" -f $result.Ok, $result.Detail)
Assert-True ($result.Keys -contains 'Ok') '创建结果包含 Ok'
Assert-True ($result.Keys -contains 'Detail') '创建结果包含 Detail'
Assert-True (-not [string]::IsNullOrWhiteSpace($result.Detail)) '创建结果包含说明文字'

if ($state.PolicyDisabled) {
    Assert-True (-not $result.Ok) '策略禁用时创建失败'
    Assert-True ($result.Detail -match '组策略') '失败原因指出组策略'
    Assert-True ($result.Detail -match 'DisableSR') '失败原因指出具体策略值，便于用户处理'
    # 工具不得擅自移除用户的策略设置。
    $policyValue = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore' `
            -Name 'DisableSR' -ErrorAction SilentlyContinue).DisableSR
    Assert-True ($policyValue -eq 1) '工具没有擅自修改组策略'
} elseif ($result.Ok) {
    Assert-True ($result.Detail -match '已创建') '成功时说明已创建'
} else {
    Write-Host '[INFO] 本机不可创建还原点（非策略原因），断言仅验证原因可读' -ForegroundColor Yellow
}

Write-Host '[PASS] Restore point honesty tests completed.' -ForegroundColor Green
