# Preflight.psm1 - 全量只读预检与兼容性报告
# 仅查询系统能力、对象存在性和模块声明，不执行任何优化。

function New-PreflightCheck {
    param(
        [Parameter(Mandatory)][string]$Level,
        [Parameter(Mandatory)][string]$Code,
        [Parameter(Mandatory)][string]$Message,
        [string]$Target = ''
    )
    [pscustomobject]@{ level=$Level; code=$Code; target=$Target; message=$Message }
}

function Test-CommandAvailable {
    param([Parameter(Mandatory)][string]$Name)
    return $null -ne (Get-Command $Name -ErrorAction SilentlyContinue)
}

function Get-NativeExitCode {
    param([scriptblock]$Action)
    $oldPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = & $Action 2>&1 | Out-String
        return @{ code=$LASTEXITCODE; output=$output.Trim() }
    } finally {
        $ErrorActionPreference = $oldPreference
    }
}

function Test-RegistryTargetReadable {
    param([Parameter(Mandatory)][string]$Path)
    if ($Path -notmatch '^(HKLM|HKCU):\\') {
        return New-PreflightCheck -Level 'error' -Code 'registry-path-invalid' -Target $Path -Message '注册表路径必须使用 HKLM:\ 或 HKCU:\ 格式'
    }
    if (Test-Path $Path) {
        try {
            $null = Get-Item -Path $Path -ErrorAction Stop
            return New-PreflightCheck -Level 'ok' -Code 'registry-readable' -Target $Path -Message '注册表键可读取'
        } catch {
            return New-PreflightCheck -Level 'error' -Code 'registry-unreadable' -Target $Path -Message $_.Exception.Message
        }
    }

    $parent = Split-Path -Parent $Path
    while ($parent -and -not (Test-Path $parent)) {
        $next = Split-Path -Parent $parent
        if ($next -eq $parent) { break }
        $parent = $next
    }
    if ($parent -and (Test-Path $parent)) {
        return New-PreflightCheck -Level 'info' -Code 'registry-will-create' -Target $Path -Message "目标键不存在；Apply 时将在可读取父键下创建: $parent"
    }
    return New-PreflightCheck -Level 'error' -Code 'registry-parent-missing' -Target $Path -Message '找不到可用注册表父路径'
}

function Test-OperationPreflight {
    param([Parameter(Mandatory)]$Op, [Parameter(Mandatory)]$Module)
    $checks = @()
    switch ($Op.type) {
        'registry' {
            $checks += Test-RegistryTargetReadable -Path $Op.path
            if ([string]::IsNullOrWhiteSpace([string]$Op.name)) {
                $checks += New-PreflightCheck -Level 'error' -Code 'registry-name-missing' -Message '注册表值名为空'
            }
            if (@('DWord','QWord','String','ExpandString','Binary') -notcontains [string]$Op.kind) {
                $checks += New-PreflightCheck -Level 'error' -Code 'registry-kind-invalid' -Target $Op.kind -Message '不支持的注册表数据类型'
            }
            # 声明的回滚清理键（本次新建 → 回滚整个删除）也要能被解析到：路径写错时在这里就报出来，
            # 而不是等回滚时才发现删不掉。键当前不存在是正常的（正是要新建它），因此只是 info。
            if (-not [string]::IsNullOrWhiteSpace([string]$Op.rollbackRemoveKey)) {
                $checks += Test-RegistryTargetReadable -Path ([string]$Op.rollbackRemoveKey)
            }
        }
        'registryAppend' {
            $checks += Test-RegistryTargetReadable -Path $Op.path
            if ([string]::IsNullOrWhiteSpace([string]$Op.name) -or @($Op.items).Count -eq 0) {
                $checks += New-PreflightCheck -Level 'error' -Code 'registry-append-invalid' -Message 'registryAppend 必须提供值名与追加项'
            }
        }
        'registryEach' {
            if (-not (Test-Path $Op.root)) {
                $checks += New-PreflightCheck -Level 'warning' -Code 'registry-root-missing' -Target $Op.root -Message '动态注册表根路径当前不存在，模块将无法匹配任何子键'
            } else {
                try {
                    $count = @(Get-ChildItem -Path $Op.root -ErrorAction Stop).Count
                    $checks += New-PreflightCheck -Level 'ok' -Code 'registry-root-readable' -Target $Op.root -Message "动态根路径可读取，当前有 $count 个子键"
                } catch {
                    $checks += New-PreflightCheck -Level 'error' -Code 'registry-root-unreadable' -Target $Op.root -Message $_.Exception.Message
                }
            }
            if (@($Op.values).Count -eq 0) {
                $checks += New-PreflightCheck -Level 'error' -Code 'registry-values-missing' -Message 'registryEach 没有 values 定义'
            }
        }
        'service' {
            $service = Get-Service -Name $Op.name -ErrorAction SilentlyContinue
            if ($service) {
                $checks += New-PreflightCheck -Level 'ok' -Code 'service-found' -Target $Op.name -Message "服务存在，当前状态 $($service.Status)"
            } elseif ($Op.optional) {
                $checks += New-PreflightCheck -Level 'info' -Code 'optional-service-missing' -Target $Op.name -Message '可选服务在当前系统不存在，Apply 时安全跳过'
            } else {
                $checks += New-PreflightCheck -Level 'warning' -Code 'required-service-missing' -Target $Op.name -Message '服务在当前系统不存在'
            }
            if (@('Automatic','Manual','Disabled') -notcontains [string]$Op.startup) {
                $checks += New-PreflightCheck -Level 'error' -Code 'service-startup-invalid' -Target $Op.startup -Message '服务启动类型无效'
            }
        }
        'task' {
            if (-not (Test-CommandAvailable 'Get-ScheduledTask')) {
                $checks += New-PreflightCheck -Level 'error' -Code 'scheduledtasks-unavailable' -Message 'ScheduledTasks 模块不可用'
            } else {
                try {
                    $tasks = @(Get-ScheduledTask -TaskPath $Op.path -ErrorAction SilentlyContinue)
                    if ($Op.task) { $tasks = @($tasks | Where-Object { $_.TaskName -eq $Op.task }) }
                    if ($tasks.Count -gt 0) {
                        $checks += New-PreflightCheck -Level 'ok' -Code 'task-found' -Target "$($Op.path)$($Op.task)" -Message "找到 $($tasks.Count) 个任务"
                    } elseif ($Op.optional) {
                        $checks += New-PreflightCheck -Level 'info' -Code 'optional-task-missing' -Target "$($Op.path)$($Op.task)" -Message '可选任务不存在，Apply 时安全跳过'
                    } else {
                        $checks += New-PreflightCheck -Level 'warning' -Code 'task-missing' -Target "$($Op.path)$($Op.task)" -Message '当前系统未找到该任务'
                    }
                } catch {
                    $checks += New-PreflightCheck -Level 'warning' -Code 'task-query-failed' -Target $Op.path -Message $_.Exception.Message
                }
            }
        }
        'command' {
            $shell = if ($Op.shell -eq 'powershell') { 'powershell.exe' } else { 'cmd.exe' }
            if (Test-CommandAvailable $shell) {
                $checks += New-PreflightCheck -Level 'ok' -Code 'shell-found' -Target $shell -Message '命令解释器可用'
            } else {
                $checks += New-PreflightCheck -Level 'error' -Code 'shell-missing' -Target $shell -Message '命令解释器不可用'
            }
            if (-not $Module.readOnly -and [string]::IsNullOrWhiteSpace([string]$Op.rollback)) {
                $checks += New-PreflightCheck -Level 'error' -Code 'command-rollback-missing' -Message '可写命令缺少 Rollback 声明'
            }
        }
        'fsutil' {
            if (Test-CommandAvailable 'fsutil.exe') {
                $query = Get-NativeExitCode { fsutil behavior query $Op.name }
                if ($query.code -eq 0 -and $query.output -match '(?:=|:)\s*\d+') {
                    $checks += New-PreflightCheck -Level 'ok' -Code 'fsutil-query-ok' -Target $Op.name -Message '当前状态可读取，能够建立回滚快照'
                } else {
                    $checks += New-PreflightCheck -Level 'warning' -Code 'fsutil-query-failed' -Target $Op.name -Message $query.output
                }
            } else {
                $checks += New-PreflightCheck -Level 'error' -Code 'fsutil-missing' -Message 'fsutil 不可用'
            }
        }
        'powercfg' {
            if (-not (Test-CommandAvailable 'powercfg.exe')) {
                $checks += New-PreflightCheck -Level 'error' -Code 'powercfg-missing' -Message 'powercfg 不可用'
            } else {
                try {
                    $values = Get-PowerCfgValues -Op $Op
                    $checks += New-PreflightCheck -Level 'ok' -Code 'power-setting-found' -Target "$($Op.subgroup)/$($Op.setting)" -Message "电源设置可查询，当前 AC=$($values.ac), DC=$($values.dc)"
                } catch {
                    $checks += New-PreflightCheck -Level 'warning' -Code 'power-setting-unavailable' -Target "$($Op.subgroup)/$($Op.setting)" -Message $_.Exception.Message
                }
            }
        }
        'powerplan' {
            if (-not (Test-CommandAvailable 'powercfg.exe')) {
                $checks += New-PreflightCheck -Level 'error' -Code 'powercfg-missing' -Message 'powercfg 不可用'
            } elseif ($Op.file) {
                # 从文件导入的计划：它本来就还不该存在（Apply 时才导入），因此判据是**文件在不在**，
                # 而不是“计划在不在”。否则每次预检都会给出一个假的“目标电源计划缺失”警告。
                $powPath = Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'config\powerplans') ([string]$Op.file)
                if (Test-Path -LiteralPath $powPath) {
                    $checks += New-PreflightCheck -Level 'ok' -Code 'power-plan-file-found' -Target $Op.file -Message '随工具分发的电源计划文件存在；Apply 时导入并切换，Rollback 时删除'
                } else {
                    $checks += New-PreflightCheck -Level 'error' -Code 'power-plan-file-missing' -Target $Op.file -Message ("电源计划文件缺失: {0}" -f $powPath)
                }
            } else {
                # 存在性以**注册表**为准。powercfg /list 不可靠：实测本机 16 个方案里只列出 3 个，
                # 连系统自带的“高性能”都不显示，用它判断会把已存在的计划误报成“未安装”。
                $schemeKey = "HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\$([string]$Op.target)"
                if (Test-Path $schemeKey) {
                    $checks += New-PreflightCheck -Level 'ok' -Code 'power-plan-found' -Target $Op.target -Message '目标电源计划存在'
                } elseif (@('SCHEME_MIN','SCHEME_MAX','SCHEME_BALANCED') -contains [string]$Op.target) {
                    $checks += New-PreflightCheck -Level 'ok' -Code 'power-plan-template-found' -Target $Op.target -Message '目标实例未安装；Apply 时将从内置模板创建，Rollback 时删除工具创建的实例'
                } else {
                    $checks += New-PreflightCheck -Level 'warning' -Code 'power-plan-missing' -Target $Op.target -Message '目标电源计划和内置模板均不可用'
                }
            }
        }
        'restorePoint' {
            if (-not (Test-CommandAvailable 'Checkpoint-Computer')) {
                $checks += New-PreflightCheck -Level 'error' -Code 'checkpoint-command-missing' -Message 'Checkpoint-Computer 不可用'
            } else {
                try {
                    $null = Get-CimClass -Namespace 'root\default' -ClassName 'SystemRestore' -ErrorAction Stop
                    $checks += New-PreflightCheck -Level 'ok' -Code 'system-restore-class-found' -Message 'WMI SystemRestore 类可用；实际创建仍受系统保护配置影响'
                } catch {
                    $checks += New-PreflightCheck -Level 'warning' -Code 'system-restore-unavailable' -Message $_.Exception.Message
                }
            }
        }
        'restartExplorer' {
            # 这个动作成立的前提是系统会自己把 shell 拉回来。前提不成立时（AutoRestartShell=0）
            # 引擎会拒绝执行，预检也应该提前说明，而不是等到用户点击才看到失败。
            $guard = Test-ExplorerAutoRestartEnabled
            if ($guard.Ok) {
                $message = if ([string]::IsNullOrWhiteSpace([string]$guard.Value)) {
                    "Winlogon 未显式设置 AutoRestartShell，按默认（shell 退出后自动重启）处理；执行时只结束进程、由系统重建 shell"
                } else {
                    "Winlogon AutoRestartShell=$($guard.Value)：结束资源管理器后系统会重新启动它"
                }
                $checks += New-PreflightCheck -Level 'ok' -Code 'explorer-autorestart-enabled' -Message $message
            } else {
                $checks += New-PreflightCheck -Level 'error' -Code 'explorer-autorestart-disabled' -Message $guard.Reason
            }
        }
        'dns' {
            foreach ($command in @('Get-NetAdapter','Get-DnsClientServerAddress','Set-DnsClientServerAddress')) {
                if (Test-CommandAvailable $command) {
                    $checks += New-PreflightCheck -Level 'ok' -Code 'dns-command-found' -Target $command -Message 'DNS 管理命令可用'
                } else {
                    $checks += New-PreflightCheck -Level 'error' -Code 'dns-command-missing' -Target $command -Message 'DNS 管理命令不可用'
                }
            }
            try {
                $count = @(Get-NetAdapter -ErrorAction Stop).Count
                $checks += New-PreflightCheck -Level $(if ($count -gt 0) {'ok'} else {'warning'}) -Code 'network-adapters' -Message "检测到 $count 个网络适配器"
            } catch {
                $checks += New-PreflightCheck -Level 'warning' -Code 'adapter-query-failed' -Message $_.Exception.Message
            }
        }
        'appxBackground' {
            if (-not (Test-CommandAvailable 'Get-AppxPackage')) {
                $checks += New-PreflightCheck -Level 'error' -Code 'appx-command-missing' -Message 'Get-AppxPackage 不可用'
            } else {
                $checks += New-PreflightCheck -Level 'ok' -Code 'appx-command-found' -Message 'AppX 查询命令可用'
            }
            $checks += Test-RegistryTargetReadable -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications'
        }
        'locked' {
            $checks += New-PreflightCheck -Level 'locked' -Code 'operation-locked' -Target $Op.name -Message '因无法完全可逆而锁定，不会执行'
        }
        default {
            $checks += New-PreflightCheck -Level 'error' -Code 'operation-type-unknown' -Target $Op.type -Message '未知操作类型'
        }
    }
    return $checks
}

function Test-ModuleContract {
    param([Parameter(Mandatory)]$Module, [Parameter(Mandatory)][string[]]$CategoryIds)
    $checks = @()
    if ([string]::IsNullOrWhiteSpace([string]$Module.id)) {
        $checks += New-PreflightCheck -Level 'error' -Code 'module-id-missing' -Message '模块 ID 为空'
    }
    if ($CategoryIds -notcontains [string]$Module.category) {
        $checks += New-PreflightCheck -Level 'error' -Code 'module-category-invalid' -Target $Module.category -Message '模块引用了不存在的分类'
    }
    if (@($Module.ops).Count -eq 0) {
        $checks += New-PreflightCheck -Level 'error' -Code 'module-ops-empty' -Message '模块没有操作定义'
    }
    if ($Module.risk -eq 'high' -and -not $Module.needConfirm -and -not $Module.locked) {
        $checks += New-PreflightCheck -Level 'error' -Code 'high-risk-confirm-missing' -Message '高风险模块必须设置 needConfirm=true'
    }
    if ($Module.locked -and @($Module.ops | Where-Object { $_.type -ne 'locked' }).Count -gt 0) {
        $checks += New-PreflightCheck -Level 'error' -Code 'locked-module-has-live-ops' -Message '锁定模块不得包含可执行操作'
    }
    if ($Module.readOnly -and @($Module.ops | Where-Object { $_.type -notin @('command','restorePoint') }).Count -gt 0) {
        $checks += New-PreflightCheck -Level 'warning' -Code 'readonly-module-mutating-type' -Message '只读模块包含可能写入系统的操作类型'
    }
    return $checks
}

function Invoke-ToolPreflight {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Modules,
        [Parameter(Mandatory)]$Categories,
        [string]$ReportPath
    )

    $started = Get-Date
    $categoryIds = @($Categories | ForEach-Object { [string]$_.id })
    $moduleReports = @()
    $duplicateIds = @($Modules | Group-Object id | Where-Object { $_.Count -gt 1 } | ForEach-Object { $_.Name })

    foreach ($module in $Modules) {
        $checks = @()
        $checks += Test-ModuleContract -Module $module -CategoryIds $categoryIds
        $condition = Test-ModuleCondition -Module $module
        if (-not $condition.Ok) {
            $checks += New-PreflightCheck -Level 'unsupported' -Code 'module-condition-failed' -Message $condition.Reason
        }
        foreach ($op in @($module.ops)) {
            $checks += Test-OperationPreflight -Op $op -Module $module
        }

        $levels = @($checks | ForEach-Object { $_.level })
        if ($module.locked) { $status = 'Locked' }
        elseif ($levels -contains 'error') { $status = 'Blocked' }
        elseif ($levels -contains 'unsupported') { $status = 'Unsupported' }
        elseif ($levels -contains 'warning') { $status = 'ReadyWithWarnings' }
        else { $status = 'Ready' }

        $moduleReports += [pscustomobject]@{
            id=$module.id
            name=$module.name
            category=$module.category
            risk=$module.risk
            status=$status
            checks=@($checks)
        }
    }

    $summary = [pscustomobject]@{
        total=@($moduleReports).Count
        ready=@($moduleReports | Where-Object status -eq 'Ready').Count
        readyWithWarnings=@($moduleReports | Where-Object status -eq 'ReadyWithWarnings').Count
        unsupported=@($moduleReports | Where-Object status -eq 'Unsupported').Count
        blocked=@($moduleReports | Where-Object status -eq 'Blocked').Count
        locked=@($moduleReports | Where-Object status -eq 'Locked').Count
        duplicateIds=$duplicateIds
    }
    $report = [pscustomobject]@{
        schemaVersion=1
        generatedAt=$started.ToString('yyyy-MM-dd HH:mm:ss')
        computer=$env:COMPUTERNAME
        user=$env:USERNAME
        osVersion=[Environment]::OSVersion.Version.ToString()
        powershell=$PSVersionTable.PSVersion.ToString()
        isAdministrator=(Test-IsAdmin)
        summary=$summary
        modules=$moduleReports
    }

    if ($ReportPath) {
        $parent = Split-Path -Parent $ReportPath
        if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        $json = $report | ConvertTo-Json -Depth 10
        [System.IO.File]::WriteAllText($ReportPath, $json, (New-Object System.Text.UTF8Encoding($false)))
    }
    return $report
}

function Show-PreflightSummary {
    param([Parameter(Mandatory)]$Report)
    $s = $Report.summary
    Write-Host ''
    Write-Host 'BaiWindowsTools 只读预检结果' -ForegroundColor Cyan
    Write-Host ("  总数: {0}  可用: {1}  带警告: {2}  不支持: {3}  阻塞: {4}  锁定: {5}" -f `
        $s.total, $s.ready, $s.readyWithWarnings, $s.unsupported, $s.blocked, $s.locked)
    foreach ($module in @($Report.modules | Where-Object { $_.status -notin @('Ready','Locked') })) {
        $color = if ($module.status -eq 'Blocked') { 'Red' } else { 'Yellow' }
        Write-Host ("  [{0}] {1} {2}" -f $module.status, $module.id, $module.name) -ForegroundColor $color
        foreach ($check in @($module.checks | Where-Object { $_.level -in @('error','warning','unsupported') })) {
            Write-Host ("      - {0}: {1}" -f $check.code, $check.message) -ForegroundColor DarkGray
        }
    }
}

Export-ModuleMember -Function Invoke-ToolPreflight, Show-PreflightSummary
