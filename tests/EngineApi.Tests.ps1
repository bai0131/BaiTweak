#Requires -Version 5.1
# EngineApi.Tests.ps1 - 只读引擎 API 测试
# 只读取系统与目录，不修改任何设置；不依赖管理员权限。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Paths.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Admin.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\AppxPolicy.psm1" -Force -DisableNameChecking
# Get-RestorePointState 依赖 RestorePoint 模块（单一实现），必须先导入。
Import-Module "$root\lib\RestorePoint.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\EngineApi.psm1" -Force -DisableNameChecking

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

$tempState = Join-Path $env:TEMP ('BWT-Api-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempState -Force | Out-Null

try {
    $load = Import-ToolModules -ConfigDir (Join-Path $root 'config')
    Assert-True $load.Ok '配置加载成功'
    Initialize-Journal -StateDir $tempState -EngineVersion '2.0.0' -CatalogVersion $load.CatalogVersion

    # ---- Get-EngineStatus ----
    $status = Get-EngineStatus -Modules $load.Modules -EngineVersion '2.0.0' -CatalogVersion $load.CatalogVersion
    Assert-True ($status.engineVersion -eq '2.0.0') '状态包含引擎版本'
    Assert-True ($status.catalogVersion -eq $load.CatalogVersion) '状态包含目录版本'
    Assert-True ($status.journal.total -eq 0) '空账本记录数为 0'
    Assert-True ($status.journal.activeApplies -eq 0) '空账本无未还原项'
    Assert-True ($status.journal.recoveryRequired -eq 0) '空账本无待恢复事务'
    Assert-True ($status.journal.path -eq (Join-Path $tempState 'journal.json')) '状态上报账本实际路径'
    Assert-True ($status.modules.Count -eq $load.Modules.Count) '状态覆盖全部模块'
    Assert-True ($status.modules.Contains('REG-01')) '状态包含模块 REG-01'
    Assert-True ($status.modules['REG-01'].status -ne '') '模块状态非空'
    # 目录里已无可逆性不足的模块（NET-02/MNT-03 于第 18 轮删除），改成不变量：
    # 凡目录里标记 locked 的模块，状态里都必须带 locked=true。没有这样的模块时自然成立。
    foreach ($lockedModule in @($load.Modules | Where-Object { $_.locked })) {
        Assert-True ($status.modules[$lockedModule.id].locked -eq $true) "锁定模块 $($lockedModule.id) 在状态中标记为 locked"
    }
    Assert-True ($status.modules['MNT-04'].readOnly -eq $true) '只读模块在状态中标记为 readOnly'
    Assert-True ($status.modules['SVC-02'].needConfirm -eq $true) '高风险模块标记需要确认'
    Assert-True ($null -ne $status.restorePoint) '状态包含还原点信息'
    Assert-True ($status.restorePoint.Keys -contains 'enabled') '还原点状态包含 enabled 字段'

    # ---- Get-EngineDnsAdapters ----
    $dnsModule = $load.Modules | Where-Object { $_.id -eq 'NET-01' } | Select-Object -First 1
    $dnsOp = @($dnsModule.ops) | Where-Object { $_.type -eq 'dns' } | Select-Object -First 1
    $dns = Get-EngineDnsAdapters -DnsOperation $dnsOp
    Assert-True ($dns.Keys -contains 'adapters') 'DNS 结果包含 adapters'
    Assert-True (@($dns.providers).Count -ge 1) 'DNS 结果附带目录中声明的提供商'
    Assert-True ($dns.providers[0].servers.Count -ge 1) '提供商包含服务器地址'
    foreach ($adapter in @($dns.adapters)) {
        Assert-True ($adapter.Keys -contains 'isStaticDns') '网卡条目包含 isStaticDns'
        Assert-True ($adapter.Keys -contains 'interfaceIndex') '网卡条目包含 interfaceIndex'
    }

    # ---- AppX 白名单与候选 ----
    Assert-True (Test-AppxWhitelisted -Name 'Microsoft.WindowsStore') '商店受保护'
    Assert-True (Test-AppxWhitelisted -Name 'Microsoft.WindowsCalculator') '计算器受保护'
    Assert-True (Test-AppxWhitelisted -Name 'Microsoft.VCLibs.140.00') 'VCLibs 运行时受保护'
    Assert-True (-not (Test-AppxWhitelisted -Name 'Microsoft.BingWeather')) '天气应用不受保护'
    Assert-True (@(Get-AppxWhitelist).Count -ge 10) '白名单包含足够多的条目'

    $appx = Get-EngineAppxCandidates
    Assert-True ($appx.Keys -contains 'scope') 'AppX 结果上报枚举范围'
    Assert-True ($appx.scope -in @('AllUsers', 'CurrentUser')) '枚举范围取值合法'
    Assert-True ($appx.total -eq @($appx.candidates).Count) 'AppX 总数与实际条目一致'
    $protectedLeak = @($appx.candidates | Where-Object { Test-AppxWhitelisted -Name $_.name })
    Assert-True ($protectedLeak.Count -eq 0) '候选列表中不含受保护应用'

    # ---- 入口脚本：输出文件为合法 JSON（与执行服务使用同一通道）----
    $apiScript = Join-Path $root 'engine-api.ps1'
    Assert-True (Test-Path $apiScript) '存在只读 API 入口脚本'
    foreach ($action in @('GetStatus', 'ListDnsAdapters', 'ListAppxCandidates')) {
        $outFile = Join-Path $tempState ("api-$action.json")
        & powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $apiScript `
            -Action $action -OutputPath $outFile | Out-Null
        Assert-True ($LASTEXITCODE -eq 0) ("{0} 退出码为 0" -f $action)
        Assert-True (Test-Path $outFile) ("{0} 生成了输出文件" -f $action)

        $raw = [System.IO.File]::ReadAllText($outFile, [System.Text.UTF8Encoding]::new($false))
        $parsed = $raw | ConvertFrom-Json
        Assert-True ($null -ne $parsed) ("{0} 输出可解析为 JSON" -f $action)
        Assert-True ($parsed.PSObject.Properties.Name -contains 'dataLocationMode') ("{0} 输出包含数据位置模式" -f $action)
        Assert-True ($parsed.PSObject.Properties.Name -contains 'stateDirectory') ("{0} 输出包含状态目录" -f $action)
    }

    # 非 ASCII 内容必须完整往返——这正是改用文件通道的原因（stdout 会因代码页不一致而损坏 JSON）
    $dnsFile = Join-Path $tempState 'api-ListDnsAdapters.json'
    $dnsParsed = [System.IO.File]::ReadAllText($dnsFile, [System.Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
    $nonAscii = @($dnsParsed.adapters | Where-Object { $_.name -match '[^\x00-\x7F]' })
    if ($nonAscii.Count -gt 0) {
        Assert-True ($nonAscii[0].name -notmatch '[\ufffd]') ('非 ASCII 适配器名未损坏: ' + $nonAscii[0].name)
    } else {
        Assert-True $true '当前适配器名均为 ASCII，跳过非 ASCII 往返断言'
    }

    # 不支持的动作必须被拒绝（ValidateSet 在进入业务逻辑前拦截）。
    # 注意：Windows PowerShell 5.1 会把子进程的 stderr 当成错误记录，EAP=Stop 时会中断测试，
    # 因此这里临时放宽首选项，只关注退出码。
    $badOut = Join-Path $tempState 'api-bad.json'
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $apiScript `
        -Action Apply -OutputPath $badOut 2>&1 | Out-Null
    $badExit = $LASTEXITCODE
    $ErrorActionPreference = $previousPreference
    Assert-True ($badExit -ne 0) '未支持的动作被拒绝'
    Assert-True (-not (Test-Path $badOut)) '被拒绝的动作不产生输出文件'

    Write-Host '[PASS] Engine API tests completed.' -ForegroundColor Green
} finally {
    Remove-Item $tempState -Recurse -Force -ErrorAction SilentlyContinue
}
