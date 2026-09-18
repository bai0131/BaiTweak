# Modules.psm1 - 数据与逻辑分离：加载 config/modules.json 与 profiles.json，
# 提供模块检索、条件过滤、状态检测（只读，不执行变更）。

# 引擎真正实现的操作类型。它必须与 modules.schema.json 的 operation.oneOf 一一对应：
# 写错的类型（拼错、或写了引擎里没有的类型）此前不会被加载期发现，要等到执行时才报“未知操作类型”，
# 而更糟的情况是引擎里恰好有个没进 schema 的处理器在跑（曾经的 hibernation 就是这样，带着不完整的快照）。
# 在这里拦下来，目录错误就在启动时暴露，而不是在执行系统变更的过程中。
$script:SupportedOperationTypes = @(
    'registry', 'registryAppend', 'registryEach',
    'service', 'task', 'command',
    'fsutil', 'powercfg', 'powerplan',
    'restorePoint', 'restartExplorer', 'dns', 'appxBackground', 'locked'
)

function Get-SupportedOperationTypes {
    <#
    .SYNOPSIS
        返回引擎真正实现的操作类型。
    .DESCRIPTION
        存在的意义是让测试能拿**引擎自己**的清单去比对目录（此前测试里另抄了一份，三处清单
        各说各话时只有人手同步才能发现）。要增删类型，改上面的 $script:SupportedOperationTypes
        与 modules.schema.json 的 operation.oneOf，测试会强制两者一致。
    #>
    [CmdletBinding()]
    param()
    return @($script:SupportedOperationTypes)
}

function Import-ToolModules {
    param([Parameter(Mandatory)][string]$ConfigDir)
    try {
        $modulesFile = Join-Path $ConfigDir 'modules.json'
        $profilesFile = Join-Path $ConfigDir 'profiles.json'
        if (-not (Test-Path $modulesFile)) { return @{ Ok = $false; Error = "找不到 $modulesFile" } }
        if (-not (Test-Path $profilesFile)) { return @{ Ok = $false; Error = "找不到 $profilesFile" } }

        $data = Get-Content $modulesFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $profileData = Get-Content $profilesFile -Raw -Encoding UTF8 | ConvertFrom-Json

        foreach ($catalog in @(
            @{ Name = 'modules.json'; Data = $data },
            @{ Name = 'profiles.json'; Data = $profileData }
        )) {
            $propertyNames = @($catalog.Data.PSObject.Properties.Name)
            if ($propertyNames -notcontains 'schemaVersion') {
                return @{ Ok = $false; Error = "$($catalog.Name) 缺少 schemaVersion" }
            }
            if ([int]$catalog.Data.schemaVersion -ne 2) {
                return @{ Ok = $false; Error = "$($catalog.Name) schemaVersion 不受支持: $($catalog.Data.schemaVersion)（仅支持 2）" }
            }
            if ($propertyNames -notcontains 'catalogVersion' -or
                [string]::IsNullOrWhiteSpace([string]$catalog.Data.catalogVersion)) {
                return @{ Ok = $false; Error = "$($catalog.Name) 缺少 catalogVersion" }
            }
        }
        if ([string]$data.catalogVersion -ne [string]$profileData.catalogVersion) {
            return @{ Ok = $false; Error = "目录版本不一致: modules.json=$($data.catalogVersion), profiles.json=$($profileData.catalogVersion)" }
        }

        $modules = @($data.modules)
        $categories = @($data.categories)
        $profiles = @($profileData.profiles)
        if ($categories.Count -eq 0) { return @{ Ok = $false; Error = 'modules.json 没有 categories 定义' } }
        if ($modules.Count -eq 0) { return @{ Ok = $false; Error = 'modules.json 没有 modules 定义' } }
        if ($profiles.Count -eq 0) { return @{ Ok = $false; Error = 'profiles.json 没有 profiles 定义' } }

        $categoryIds = @{}
        foreach ($category in $categories) {
            $categoryId = [string]$category.id
            if ([string]::IsNullOrWhiteSpace($categoryId) -or $categoryIds.ContainsKey($categoryId)) {
                return @{ Ok = $false; Error = "分类 ID 缺失或重复: $categoryId" }
            }
            $categoryIds[$categoryId] = $true
        }

        $moduleIds = @{}
        $operationIds = @{}
        foreach ($module in $modules) {
            $moduleId = [string]$module.id
            if ([string]::IsNullOrWhiteSpace($moduleId) -or $moduleIds.ContainsKey($moduleId)) {
                return @{ Ok = $false; Error = "模块 ID 缺失或重复: $moduleId" }
            }
            $moduleIds[$moduleId] = $true
            if (-not $categoryIds.ContainsKey([string]$module.category)) {
                return @{ Ok = $false; Error = "模块 $moduleId 引用了不存在的分类: $($module.category)" }
            }

            $ops = @($module.ops)
            if ($ops.Count -eq 0) { return @{ Ok = $false; Error = "模块 $moduleId 没有 ops 定义" } }
            if ([string]$module.risk -eq 'high' -and -not [bool]$module.locked -and -not [bool]$module.needConfirm) {
                return @{ Ok = $false; Error = "高风险模块 $moduleId 必须设置 needConfirm=true" }
            }
            if ([bool]$module.locked -and @($ops | Where-Object { [string]$_.type -ne 'locked' }).Count -gt 0) {
                return @{ Ok = $false; Error = "锁定模块 $moduleId 只能包含 locked 操作" }
            }

            foreach ($op in $ops) {
                $operationId = [string]$op.operationId
                if ($script:SupportedOperationTypes -notcontains [string]$op.type) {
                    return @{
                        Ok = $false
                        Error = "模块 $moduleId 的操作 $operationId 使用了引擎不支持的类型 '$($op.type)'；支持的类型: $($script:SupportedOperationTypes -join ', ')"
                    }
                }
                $isStateChanging = (-not [bool]$module.readOnly) -and ([string]$op.type -ne 'locked')
                if ($isStateChanging -and [string]::IsNullOrWhiteSpace($operationId)) {
                    return @{ Ok = $false; Error = "状态变更操作缺少 operationId: 模块 $moduleId，类型 $($op.type)" }
                }
                if (-not [string]::IsNullOrWhiteSpace($operationId)) {
                    if ($operationIds.ContainsKey($operationId)) {
                        return @{ Ok = $false; Error = "操作 ID 重复: $operationId" }
                    }
                    $operationIds[$operationId] = $true
                }
            }
        }

        $profileIds = @{}
        foreach ($profile in $profiles) {
            $profileId = [string]$profile.id
            if ([string]::IsNullOrWhiteSpace($profileId) -or $profileIds.ContainsKey($profileId)) {
                return @{ Ok = $false; Error = "配置方案 ID 缺失或重复: $profileId" }
            }
            $profileIds[$profileId] = $true
            $profileModuleIds = @{}
            foreach ($moduleRef in @($profile.modules)) {
                $moduleRefId = [string]$moduleRef
                if (-not $moduleIds.ContainsKey($moduleRefId)) {
                    return @{ Ok = $false; Error = "配置方案 $profileId 引用了不存在的模块: $moduleRefId" }
                }
                if ($profileModuleIds.ContainsKey($moduleRefId)) {
                    return @{ Ok = $false; Error = "配置方案 $profileId 重复引用模块: $moduleRefId" }
                }
                $profileModuleIds[$moduleRefId] = $true
            }
        }

        return @{
            Ok = $true
            SchemaVersion = 2
            CatalogVersion = [string]$data.catalogVersion
            Modules = $modules
            Categories = $categories
            Profiles = $profiles
        }
    } catch {
        return @{ Ok = $false; Error = $_.Exception.Message }
    }
}

function Get-ModuleById {
    param([Parameter(Mandatory)]$Modules, [Parameter(Mandatory)][string]$Id)
    foreach ($m in $Modules) { if ($m.id -eq $Id) { return $m } }
    return $null
}

function Get-ModulesByCategory {
    param([Parameter(Mandatory)]$Modules, [Parameter(Mandatory)][string]$Category)
    return @($Modules | Where-Object { $_.category -eq $Category })
}

function Test-ModuleCondition {
    # 条件系统：winMin/winMax（如 "10.0.22000"）、buildMin、service（存在才可用）
    param([Parameter(Mandatory)]$Module)
    if ($Module.conditions) {
        $c = $Module.conditions
        if ($c.service) {
            foreach ($svcName in @($c.service)) {
                if (-not (Get-Service -Name $svcName -ErrorAction SilentlyContinue)) {
                    return @{ Ok = $false; Reason = "本机不存在服务: $svcName" }
                }
            }
        }
        if ($c.buildMin) {
            $build = [version](Get-CimInstance Win32_OperatingSystem).Version
            if ($build -lt [version]$c.buildMin) {
                return @{ Ok = $false; Reason = "需要 Windows 构建号 ≥ $($c.buildMin)" }
            }
        }
    }
    return @{ Ok = $true; Reason = '' }
}

function Get-ModuleStatus {
    # 只读状态检测：比对当前系统状态与模块目标值
    # 返回: 'Locked' | 'Applied' | 'NotApplied' | 'Partial' | 'Unknown'
    #       （命令类无法静态判定时依赖账本）
    param([Parameter(Mandatory)]$Module)

    # 锁定模块永远不会被执行，“是否已应用”没有意义；
    # 返回专有状态而不是 Unknown，避免调用方误以为只是检测失败。
    if ($Module.locked) { return 'Locked' }

    $checked = 0; $matched = 0
    foreach ($op in @($Module.ops)) {
        switch ($op.type) {
            'registry' {
                $checked++
                try {
                    $item = Get-ItemProperty -Path $op.path -Name $op.name -ErrorAction Stop
                    $cur = $item.($op.name)
                    if ($cur -eq $op.data) { $matched++ }
                } catch { }
            }
            'service' {
                $checked++
                $svc = Get-Service -Name $op.name -ErrorAction SilentlyContinue
                if ($svc) {
                    $startVal = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$($op.name)" -Name Start -ErrorAction SilentlyContinue).Start
                    $targetMap = @{ Disabled = 4; Manual = 3; Automatic = 2 }
                    if ($null -ne $startVal -and $startVal -eq $targetMap[$op.startup]) { $matched++ }
                }
            }
            'task' {
                $checked++
                try {
                    $tasks = @(Get-ScheduledTask -TaskPath $op.path -ErrorAction SilentlyContinue)
                    if ($op.task) { $tasks = @($tasks | Where-Object { $_.TaskName -eq $op.task }) }
                    if ($tasks.Count -gt 0) {
                        $enabled = @($tasks | Where-Object { $_.State -ne 'Disabled' })
                        if ($enabled.Count -eq 0) { $matched++ }
                    } else {
                        # 任务不存在视为已生效（无可禁用项）
                        $matched++
                    }
                } catch { }
            }
            'powercfg' {
                $checked++
                try {
                    $out = powercfg /q SCHEME_CURRENT $op.subgroup $op.setting 2>$null | Out-String
                    if ($out -match '0x([0-9a-fA-F]+)\s*$') { }
                    # powercfg /q 输出多行 AC/DC 值，逐行匹配
                    $lines = @($out -split "`r?`n" | Where-Object { $_ -match 'Current (AC|DC) Power Setting' })
                    $okAll = ($lines.Count -ge 2)
                    foreach ($line in $lines) {
                        if ($line -match '0x([0-9a-fA-F]+)') {
                            if ([Convert]::ToInt64($Matches[1],16) -ne [int64]$op.data) { $okAll = $false }
                        }
                    }
                    if ($okAll) { $matched++ }
                } catch { }
            }
            default { }
        }
    }

    if ($checked -eq 0) {
        # 无法静态判定（command/appx/dns/powerplan 类）→ 依据账本
        if (Get-ModuleLastApply -ModuleId $Module.id) { return 'Applied' } else { return 'Unknown' }
    }
    if ($matched -eq $checked) { return 'Applied' }
    if ($matched -gt 0) { return 'Partial' }
    return 'NotApplied'
}

Export-ModuleMember -Function Import-ToolModules, Get-ModuleById, Get-ModulesByCategory,
    Test-ModuleCondition, Get-ModuleStatus, Get-SupportedOperationTypes
