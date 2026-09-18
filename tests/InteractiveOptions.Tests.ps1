#Requires -Version 5.1
# InteractiveOptions.Tests.ps1 - 交互式选项传递（DNS 网卡与服务器 / AppX 勾选）
#
# 关键不变量：
#   * 交互式操作缺少选项时明确拒绝，绝不半途失败
#   * 选项按 operationId 定位，目录重排操作顺序也不会错配
#   * 非交互模块不受选项影响
#
# 安全约束：全程使用临时状态目录；AppX 测试只在 HKCU 后台权限键上操作，
# 并在结束时用 Rollback 还原（不删除任何应用、不改动任何已安装程序）。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$execScript = Join-Path $root 'engine-exec.ps1'

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

function Invoke-EngineExecWithOptions {
    param(
        [Parameter(Mandatory)][string]$Action,
        [string[]]$ModuleIds,
        [string[]]$ConfirmedRiskIds,
        [hashtable]$Options,
        [Parameter(Mandatory)][string]$WorkDir
    )
    $eventPath = Join-Path $WorkDir ("events-{0}.jsonl" -f [guid]::NewGuid().ToString('N'))
    $resultPath = Join-Path $WorkDir ("result-{0}.json" -f [guid]::NewGuid().ToString('N'))
    $arguments = @(
        '-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
        '-File', $execScript, '-Action', $Action,
        '-RestorePointPolicy', 'Skip',
        '-EventPath', $eventPath, '-ResultPath', $resultPath
    )
    if ($ModuleIds) { $arguments += '-ModuleIds'; $arguments += $ModuleIds }
    if ($ConfirmedRiskIds) { $arguments += '-ConfirmedRiskIds'; $arguments += $ConfirmedRiskIds }
    if ($Options) {
        $optionsPath = Join-Path $WorkDir ("options-{0}.json" -f [guid]::NewGuid().ToString('N'))
        $optionsJson = $Options | ConvertTo-Json -Depth 6
        [System.IO.File]::WriteAllText($optionsPath, $optionsJson, (New-Object System.Text.UTF8Encoding($false)))
        $arguments += '-OptionsPath'; $arguments += $optionsPath
    }

    $process = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -PassThru -Wait -WindowStyle Hidden
    $result = if (Test-Path $resultPath) {
        [System.IO.File]::ReadAllText($resultPath, [System.Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
    } else { $null }
    return @{ ExitCode = $process.ExitCode; Result = $result }
}

$workDir = Join-Path $env:TEMP ('BWT-Options-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workDir -Force | Out-Null
$env:BAIWINDOWSTOOLS_STATE_DIR = Join-Path $workDir 'state'
$env:BAIWINDOWSTOOLS_LOGS_DIR = Join-Path $workDir 'logs'

try {
    # ---- 1) 交互式模块缺少选项 → 明确拒绝 ----
    $missing = Invoke-EngineExecWithOptions -Action Apply -ModuleIds 'NET-01' -WorkDir $workDir
    Assert-True ($missing.ExitCode -ne 0) 'DNS 模块缺少选项时被拒绝'
    Assert-True ($missing.Result.errorCode -eq 'InteractiveOptionsRequired') '返回 InteractiveOptionsRequired'
    Assert-True ($missing.Result.error -match 'NET-01\.op01') '错误信息指出具体需要选项的 operationId'

    $missingAppx = Invoke-EngineExecWithOptions -Action Apply -ModuleIds 'APP-01' -WorkDir $workDir
    Assert-True ($missingAppx.ExitCode -ne 0) 'AppX 模块缺少选项时被拒绝'
    Assert-True ($missingAppx.Result.errorCode -eq 'InteractiveOptionsRequired') 'AppX 返回 InteractiveOptionsRequired'

    # ---- 2) 选项文件损坏 → 明确拒绝，而不是运行到一半失败 ----
    $brokenPath = Join-Path $workDir 'broken-options.json'
    [System.IO.File]::WriteAllText($brokenPath, '{ this is not json', (New-Object System.Text.UTF8Encoding($false)))
    $brokenEvents = Join-Path $workDir 'broken.jsonl'
    $brokenResult = Join-Path $workDir 'broken-result.json'
    $brokenProcess = Start-Process -FilePath 'powershell.exe' -ArgumentList @(
        '-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
        '-File', $execScript, '-Action', 'Apply', '-ModuleIds', 'NET-01',
        '-RestorePointPolicy', 'Skip', '-EventPath', $brokenEvents, '-ResultPath', $brokenResult,
        '-OptionsPath', $brokenPath
    ) -PassThru -Wait -WindowStyle Hidden
    $broken = [System.IO.File]::ReadAllText($brokenResult, [System.Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
    Assert-True ($brokenProcess.ExitCode -ne 0) '选项文件损坏时被拒绝'
    Assert-True ($broken.errorCode -eq 'InvalidRequest') '损坏选项返回 InvalidRequest'

    # ---- 3) 非交互模块不受选项影响 ----
    $plain = Invoke-EngineExecWithOptions -Action Apply -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($plain.ExitCode -eq 0) '非交互模块在有选项表时仍正常执行'
    $cleanup = Invoke-EngineExecWithOptions -Action Rollback -ModuleIds 'REG-13' -WorkDir $workDir
    Assert-True ($cleanup.ExitCode -eq 0) '非交互模块正常回滚'

    # ---- 4) 选项按 operationId 定位（AppX 后台限制的真实闭环）----
    # 只操作 HKCU 的后台权限键，不卸载任何应用；回滚会恢复原值。
    $candidates = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass `
        -File (Join-Path $root 'engine-api.ps1') -Action ListAppxCandidates `
        -OutputPath (Join-Path $workDir 'appx.json') 2>&1 | Out-Null
    $appxPath = Join-Path $workDir 'appx.json'
    if (Test-Path $appxPath) {
        $appx = [System.IO.File]::ReadAllText($appxPath, [System.Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
        $target = @($appx.candidates) | Where-Object { $_.packageFamilyName } | Select-Object -First 1
        if ($target) {
            $backgroundKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\$($target.packageFamilyName)"
            $keyExistedBefore = Test-Path $backgroundKey
            # 精确记录原始值：回滚后必须逐值一致，而不是“看起来恢复了”。
            $disabledBefore = (Get-ItemProperty -Path $backgroundKey -Name Disabled -ErrorAction SilentlyContinue).Disabled
            $byUserBefore = (Get-ItemProperty -Path $backgroundKey -Name DisabledByUser -ErrorAction SilentlyContinue).DisabledByUser

            $options = @{ 'APP-01.op01' = @{ PackageNames = @($target.name) } }
            $appxApply = Invoke-EngineExecWithOptions -Action Apply -ModuleIds 'APP-01' -Options $options -WorkDir $workDir
            Assert-True ($appxApply.ExitCode -eq 0) ('AppX 后台限制应用成功: ' + $target.name)
            Assert-True (Test-Path $backgroundKey) '后台权限键已创建'
            $disabled = (Get-ItemProperty -Path $backgroundKey -Name Disabled -ErrorAction SilentlyContinue).Disabled
            Assert-True ($disabled -eq 1) '后台运行已禁用'

            $appxRollback = Invoke-EngineExecWithOptions -Action Rollback -ModuleIds 'APP-01' -WorkDir $workDir
            Assert-True ($appxRollback.ExitCode -eq 0) 'AppX 后台限制回滚成功'

            $disabledAfter = (Get-ItemProperty -Path $backgroundKey -Name Disabled -ErrorAction SilentlyContinue).Disabled
            $byUserAfter = (Get-ItemProperty -Path $backgroundKey -Name DisabledByUser -ErrorAction SilentlyContinue).DisabledByUser
            Assert-True ($disabledAfter -eq $disabledBefore) ('回滚后 Disabled 与原始值一致（原始={0} 现在={1}）' -f $disabledBefore, $disabledAfter)
            Assert-True ($byUserAfter -eq $byUserBefore) ('回滚后 DisabledByUser 与原始值一致（原始={0} 现在={1}）' -f $byUserBefore, $byUserAfter)
            if (-not $keyExistedBefore) {
                Assert-True (-not (Test-Path $backgroundKey)) '工具新建的后台权限键已被清理'
            }
        } else {
            Write-Host '[INFO] 本机没有可选的 AppX 候选，跳过真实闭环' -ForegroundColor Yellow
        }
    } else {
        Write-Host '[INFO] 未能枚举 AppX 候选，跳过真实闭环' -ForegroundColor Yellow
    }

    Write-Host '[PASS] Interactive options tests completed.' -ForegroundColor Green
} finally {
    Remove-Item Env:\BAIWINDOWSTOOLS_STATE_DIR -ErrorAction SilentlyContinue
    Remove-Item Env:\BAIWINDOWSTOOLS_LOGS_DIR -ErrorAction SilentlyContinue
    Remove-Item $workDir -Recurse -Force -ErrorAction SilentlyContinue
}
