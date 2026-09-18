#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root\lib\Admin.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Journal.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Modules.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\RestorePoint.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Executor.psm1" -Force -DisableNameChecking
Import-Module "$root\lib\Preflight.psm1" -Force -DisableNameChecking

function Assert-True([bool]$Value, [string]$Message) {
    if (-not $Value) { throw "ASSERT FAILED: $Message" }
    Write-Host "[PASS] $Message" -ForegroundColor Green
}

$load = Import-ToolModules -ConfigDir "$root\config"
Assert-True $load.Ok '配置加载成功'
Assert-True ($load.SchemaVersion -eq 2) '加载 schemaVersion 2'
Assert-True ($load.CatalogVersion -eq '1.0.0') '加载 catalogVersion 1.0.0'
Assert-True ($load.Categories.Count -eq 12) '目录包含 12 个分类'
# 不要把模块数量写死：那是每加一个模块都要来改一次的脆弱断言。真正要守住的是「加载不丢模块」。
$rawCatalog = Get-Content "$root\config\modules.json" -Raw -Encoding UTF8 | ConvertFrom-Json
Assert-True ($load.Modules.Count -eq @($rawCatalog.modules).Count) `
    ("目录里的模块全部加载（{0} 个）" -f $load.Modules.Count)
$rawProfileCatalog = Get-Content "$root\config\profiles.json" -Raw -Encoding UTF8 | ConvertFrom-Json
Assert-True ($load.Profiles.Count -eq @($rawProfileCatalog.profiles).Count) `
    ("配置方案全部加载（{0} 个）" -f $load.Profiles.Count)

# 「需要重启资源管理器」的标记必须与模块说明一致：说明里承诺了要重启，界面才会提示；
# 反过来声明了标记却不写说明，用户点完应用会以为工具什么都没做。两边一起守。
$restartFlagged = @($load.Modules | Where-Object { $_.needsExplorerRestart })
Assert-True ($restartFlagged.Count -gt 0) '目录里存在标记为「需要重启资源管理器」的模块'
$flagWithoutText = @($restartFlagged | Where-Object { [string]$_.desc -notmatch '重启资源管理器' })
Assert-True ($flagWithoutText.Count -eq 0) ("打了 needsExplorerRestart 的模块说明里都写明了要重启资源管理器（缺说明: {0}）" -f (($flagWithoutText | ForEach-Object { $_.id }) -join ','))

# 含「重启资源管理器」动作的预设必须把它放在最后一步，否则重启之后的模块改动又要等下一次重启。
$restartModuleIds = @($load.Modules | Where-Object {
    @($_.ops | Where-Object { [string]$_.type -eq 'restartExplorer' }).Count -gt 0
} | ForEach-Object { [string]$_.id })
Assert-True ($restartModuleIds.Count -eq 1) '目录里有且只有一个重启资源管理器的模块'
foreach ($profile in @($load.Profiles)) {
    $ids = @($profile.modules | ForEach-Object { [string]$_ })
    $restartIndex = -1
    for ($i = 0; $i -lt $ids.Count; $i++) { if ($restartModuleIds -contains $ids[$i]) { $restartIndex = $i } }
    if ($restartIndex -ge 0) {
        Assert-True ($restartIndex -eq $ids.Count - 1) ("预设 {0} 把重启资源管理器放在了最后一步" -f $profile.id)
    }
}

$categoryIds = @($load.Categories | ForEach-Object { [string]$_.id })
$moduleIds = @($load.Modules | ForEach-Object { [string]$_.id })
$profileIds = @($load.Profiles | ForEach-Object { [string]$_.id })
$operations = @($load.Modules | ForEach-Object { @($_.ops) })
$operationIds = @($operations | ForEach-Object { [string]$_.operationId })
Assert-True ((@($categoryIds | Select-Object -Unique).Count) -eq $categoryIds.Count) '分类 ID 全部唯一'
Assert-True ((@($moduleIds | Select-Object -Unique).Count) -eq $moduleIds.Count) '模块 ID 全部唯一'
Assert-True ((@($profileIds | Select-Object -Unique).Count) -eq $profileIds.Count) '配置方案 ID 全部唯一'
Assert-True ((@($operationIds | Where-Object { [string]::IsNullOrWhiteSpace($_) }).Count) -eq 0) '所有操作均有 operationId'
Assert-True ((@($operationIds | Select-Object -Unique).Count) -eq $operationIds.Count) 'operationId 全部唯一'
Assert-True ((@($load.Modules | Where-Object { $categoryIds -notcontains [string]$_.category }).Count) -eq 0) '所有模块分类引用有效'
$invalidProfileRefs = @($load.Profiles | ForEach-Object { @($_.modules) } | Where-Object { $moduleIds -notcontains [string]$_ })
Assert-True ($invalidProfileRefs.Count -eq 0) '所有配置方案模块引用有效'
Assert-True (Test-Path "$root\config\modules.schema.json") '模块 JSON Schema 存在'
Assert-True (Test-Path "$root\config\profiles.schema.json") '配置方案 JSON Schema 存在'
$moduleSchema = Get-Content "$root\config\modules.schema.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$profileSchema = Get-Content "$root\config\profiles.schema.json" -Raw -Encoding UTF8 | ConvertFrom-Json
Assert-True ($moduleSchema.'$schema' -eq 'https://json-schema.org/draft/2020-12/schema') '模块 Schema 使用 draft 2020-12'
Assert-True ($profileSchema.'$schema' -eq 'https://json-schema.org/draft/2020-12/schema') '配置方案 Schema 使用 draft 2020-12'

$reportPath = Join-Path $env:TEMP ('BWT-Preflight-' + [guid]::NewGuid() + '.json')
$fixtureDir = Join-Path $env:TEMP ('BWT-CatalogFixture-' + [guid]::NewGuid())
try {
    $report = Invoke-ToolPreflight -Modules $load.Modules -Categories $load.Categories -ReportPath $reportPath
    Assert-True ($report.summary.total -eq $load.Modules.Count) '预检覆盖全部已加载模块'
    Assert-True ($report.summary.blocked -eq 0) '没有阻塞模块'
    # 不写死数字：第 18 轮删除了 NET-02/MNT-03（目录里已无 locked 模块），以后再加也不该让这条失败。
    # 它守的是「预检如实报告锁定项」这个不变量。
    $lockedInCatalog = @($load.Modules | Where-Object { $_.locked }).Count
    Assert-True ($report.summary.locked -eq $lockedInCatalog) '锁定数与目录里标记 locked 的模块数一致'
    Assert-True (($report.summary.ready + $report.summary.readyWithWarnings + $report.summary.unsupported + $report.summary.blocked + $report.summary.locked) -eq $load.Modules.Count) '预检状态统计完整（各状态之和等于模块数）'
    Assert-True (Test-Path $reportPath) 'JSON 报告已生成'
    $diskReport = Get-Content $reportPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($diskReport.modules.Count -eq $load.Modules.Count) '磁盘报告包含全部模块'

    $null = New-Item -ItemType Directory -Path $fixtureDir
    $badModules = [ordered]@{
        schemaVersion = 2
        catalogVersion = '1.0.0'
        categories = @([ordered]@{ id='REG'; name='注册表'; desc='测试分类' })
        modules = @([ordered]@{
            id='REG-01'; name='损坏的测试模块'; category='REG'; risk='low'; desc='缺少 operationId'
            ops=@([ordered]@{ type='registry'; path='HKCU:\Software\BaiWindowsTools'; name='Fixture'; kind='DWord'; data=1 })
        })
    }
    $badProfiles = [ordered]@{
        schemaVersion = 2
        catalogVersion = '1.0.0'
        profiles = @([ordered]@{ id='fixture'; name='测试方案'; desc='测试'; modules=@('REG-01') })
    }
    $badModules | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $fixtureDir 'modules.json') -Encoding UTF8
    $badProfiles | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $fixtureDir 'profiles.json') -Encoding UTF8
    $badLoad = Import-ToolModules -ConfigDir $fixtureDir
    Assert-True (-not $badLoad.Ok) '损坏的内存构建目录被拒绝'
    Assert-True ($badLoad.Error -match 'operationId') '损坏目录返回 operationId 校验错误'

    # 未知/拼错的操作类型必须在**加载期**被拒绝。此前不检查类型，写错的类型要等到执行系统变更时
    # 才报“未知操作类型”；更糟的是引擎里若恰好有个没进 schema 的处理器，它会带着不完整的快照运行
    # （曾经的 hibernation 处理器就是这样：目录与 schema 都没有该类型，快照还是 proxy 值）。
    $unknownTypeDir = Join-Path $fixtureDir 'unknown-type'
    New-Item -ItemType Directory -Path $unknownTypeDir -Force | Out-Null
    $unknownTypeModules = [ordered]@{
        schemaVersion = 2
        catalogVersion = '1.0.0'
        categories = @([ordered]@{ id='REG'; name='注册表'; desc='测试分类' })
        modules = @([ordered]@{
            id='BAD-01'; name='类型写错的模块'; category='REG'; risk='low'; desc='操作类型不存在'
            ops=@([ordered]@{ type='hibernation'; operationId='BAD-01.op01'; enabled=$false })
        })
    }
    $unknownTypeProfiles = [ordered]@{
        schemaVersion = 2
        catalogVersion = '1.0.0'
        profiles = @([ordered]@{ id='fixture'; name='测试方案'; desc='测试'; modules=@('BAD-01') })
    }
    $unknownTypeModules | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $unknownTypeDir 'modules.json') -Encoding UTF8
    $unknownTypeProfiles | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $unknownTypeDir 'profiles.json') -Encoding UTF8
    $unknownTypeLoad = Import-ToolModules -ConfigDir $unknownTypeDir
    Assert-True (-not $unknownTypeLoad.Ok) '未知操作类型在加载期被拒绝'
    Assert-True ($unknownTypeLoad.Error -match 'hibernation') '错误信息点名不支持的类型'

    # 反过来：目录里每个真实使用的类型都必须在引擎支持集合内（防止 schema 与引擎各说各话）。
    # 这份清单仍手写（它是人工核对过的期望），但下面同时要求它与引擎自己的清单完全一致，
    # 这样“引擎加了类型却忘了改这份测试”或反过来都不会静默通过。
    $supportedTypes = @(
        'registry','registryAppend','registryEach','service','task','command',
        'fsutil','powercfg','powerplan','restorePoint','restartExplorer','dns','appxBackground','locked'
    )
    $engineTypes = @(Get-SupportedOperationTypes)
    $typeDiff = @($engineTypes | Where-Object { $supportedTypes -notcontains $_ }) +
                @($supportedTypes | Where-Object { $engineTypes -notcontains $_ })
    Assert-True ($typeDiff.Count -eq 0) ("引擎支持的类型与测试期望完全一致（差异: {0}）" -f ($typeDiff -join ','))
    $declaredTypes = @($load.Modules | ForEach-Object { $_.ops } | ForEach-Object { [string]$_.type } | Sort-Object -Unique)
    $unsupported = @($declaredTypes | Where-Object { $supportedTypes -notcontains $_ })
    Assert-True ($unsupported.Count -eq 0) ("目录里没有引擎不支持的操作类型（发现: {0}）" -f ($unsupported -join ','))

    # 目录里声明 file 的 powerplan 操作：.pow 必须真的随仓库分发，且 target 必须是固定 GUID。
    # 前者决定用户点击时会不会"找不到文件"，后者决定回滚能不能精确定位要删除的计划——两者都是
    # 打包/目录层面的错误，放到加载期/测试期发现，而不是等用户在真机上踩到。
    $powerPlanOps = @($load.Modules | ForEach-Object {
        $module = $_
        @($module.ops) | Where-Object { $_.file } | ForEach-Object { [pscustomobject]@{ Module = $module.id; Op = $_ } }
    })
    Assert-True ($powerPlanOps.Count -ge 1) '目录里存在「从文件导入」的电源计划操作'
    foreach ($entry in $powerPlanOps) {
        $powPath = Join-Path $root ('config\powerplans\' + [string]$entry.Op.file)
        Assert-True (Test-Path -LiteralPath $powPath) ("$($entry.Module) 引用的电源计划文件存在: $($entry.Op.file)")
        Assert-True ([string]$entry.Op.target -match '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') `
            ("$($entry.Module) 的 target 是固定 GUID（回滚据此删除导入的计划）")
    }

    Write-Host '[PASS] Preflight and catalog contract tests completed.' -ForegroundColor Green
} finally {
    Remove-Item $reportPath -Force -ErrorAction SilentlyContinue
    Remove-Item $fixtureDir -Recurse -Force -ErrorAction SilentlyContinue
}
