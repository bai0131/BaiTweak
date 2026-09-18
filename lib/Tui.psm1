# Tui.psm1 - 文本菜单界面（薄层：渲染 + 交互，所有变更通过 Executor 引擎执行）

$script:Modules = $null
$script:Categories = $null
$script:Profiles = $null
$script:ToolRoot = $null
$script:RestorePointCreatedThisSession = $false

# ---------- 渲染辅助 ----------

function Write-Line { param([string]$Char = '=', [ConsoleColor]$Color = 'DarkCyan')
    Write-Host (($Char * 62)) -ForegroundColor $Color
}

function Write-Header {
    Clear-Host
    $summary = Get-JournalSummary
    Write-Line
    Write-Host '  BaiWindowsTools - Windows 系统优化工具箱' -ForegroundColor Cyan
    Write-Host ('  [管理员: 已提权]  [账本: {0} 条记录 / {1} 项未还原]  [本会话还原点: {2}]' -f `
        $summary.Total, $summary.ActiveApps, $(if ($script:RestorePointCreatedThisSession) { '已创建' } else { '未创建' })) -ForegroundColor DarkGray
    Write-Line
}

function Get-RiskTag {
    param($Module)
    if ($Module.needConfirm) { return '[高风险|需确认]' }
    switch ($Module.risk) { 'high' { return '[高风险]' } 'medium' { return '[中风险]' } default { return '[低风险]' } }
}

function Get-StatusTag {
    param($Module)
    switch (Get-ModuleStatus -Module $Module) {
        'Applied'    { $t = '[已应用]'; $c = 'Green' }
        'Partial'    { $t = '[部分 ]'; $c = 'Yellow' }
        'NotApplied' { $t = '[未应用]'; $c = 'DarkGray' }
        'Locked'     { $t = '[锁定 ]'; $c = 'DarkYellow' }
        default      { $t = '[ ---- ]'; $c = 'DarkGray' }
    }
    return @{ Text = $t; Color = $c }
}

function Read-MenuChoice {
    param([string]$Prompt = '请输入编号并回车')
    Write-Host ''
    Read-Host $Prompt
}

# ---------- 还原点前置 ----------

function Confirm-RestorePointBeforeBatch {
    param([switch]$Force)
    if ($script:RestorePointCreatedThisSession -and -not $Force) { return $true }
    Write-Host ''
    Write-Host '批量执行前将创建系统还原点 (可随时在系统属性中还原整机状态)。' -ForegroundColor Yellow
    $ans = Read-Host '立即创建? (y=创建 / s=跳过 / n=取消操作)'
    if ($ans -eq 'n') { return $false }
    if ($ans -eq 's') { return $true }
    Write-Host '正在创建还原点...' -ForegroundColor Gray
    $r = New-ToolRestorePoint -Description 'BaiWindowsTools 批量优化前'
    if ($r.Ok) {
        Write-Host ("[OK] {0}" -f $r.Detail) -ForegroundColor Green
        $script:RestorePointCreatedThisSession = $true
        return $true
    }
    Write-Host ("[!!] 还原点创建失败: {0}" -f $r.Detail) -ForegroundColor Red
    $ans = Read-Host '仍然继续执行? (y=继续 / n=取消)'
    return ($ans -eq 'y')
}

function Confirm-IfNeeded {
    param([Parameter(Mandatory)]$Module)
    if (-not $Module.needConfirm) { return $true }
    Write-Host ''
    Write-Host ("[!!] {0} ({1}) 属于高风险项，可能影响: {2}" -f $Module.name, $Module.id, $Module.desc) -ForegroundColor Red
    $ans = Read-Host '确认执行? (输入 yes 确认 / 其他取消)'
    return ($ans -eq 'yes')
}

# ---------- 结果展示 ----------

function Show-OpResults {
    param([Parameter(Mandatory)]$Results, [string]$Title = '执行结果')
    Write-Host ''
    Write-Host "-- $Title --" -ForegroundColor Cyan
    $i = 0
    foreach ($r in @($Results)) {
        $i++
        if ($r.skipped) { $tag = '[跳过]'; $c = 'DarkYellow' }
        elseif ($r.ok)  { $tag = '[OK]  '; $c = 'Green' }
        else            { $tag = '[失败]'; $c = 'Red' }
        $detail = if ($r.detail) { $r.detail } else { '' }
        if ($detail.Length -gt 90) { $detail = $detail.Substring(0, 90) + '...' }
        Write-Host ("  {0} #{1} {2}  {3}" -f $tag, $i, $r.type, $detail) -ForegroundColor $c
    }
    Read-Host '按回车返回'
}

# ---------- 交互式操作参数采集 (DNS / AppX) ----------

function Get-DnsOverride {
    param([Parameter(Mandatory)]$DnsOp)
    $adapters = @(Get-NetAdapter | Where-Object { $_.Status -eq 'Up' })
    if ($adapters.Count -eq 0) { Write-Host '[!!] 未发现活动网卡'; return $null }
    Write-Host ''
    Write-Host '选择网卡:' -ForegroundColor Cyan
    for ($i = 0; $i -lt $adapters.Count; $i++) {
        Write-Host ("  {0}) {1}  ({2})" -f ($i + 1), $adapters[$i].Name, $adapters[$i].InterfaceDescription)
    }
    $pick = Read-Host '网卡编号'
    $idx = 0
    if (-not [int]::TryParse($pick, [ref]$idx) -or $idx -lt 1 -or $idx -gt $adapters.Count) { Write-Host '[!!] 无效选择'; return $null }
    $nic = $adapters[$idx - 1]

    Write-Host ''
    Write-Host '选择 DNS:' -ForegroundColor Cyan
    $providers = @($DnsOp.providers)
    for ($i = 0; $i -lt $providers.Count; $i++) {
        Write-Host ("  {0}) {1}" -f ($i + 1), $providers[$i].name)
    }
    Write-Host ("  {0}) 恢复 DHCP 自动获取" -f ($providers.Count + 1))
    $pick2 = Read-Host 'DNS 编号'
    $idx2 = 0
    if (-not [int]::TryParse($pick2, [ref]$idx2) -or $idx2 -lt 1 -or $idx2 -gt ($providers.Count + 1)) { Write-Host '[!!] 无效选择'; return $null }
    if ($idx2 -le $providers.Count) {
        return @{ NicIndex = $nic.InterfaceIndex; Servers = $providers[$idx2 - 1].servers; Dhcp = $false }
    }
    return @{ NicIndex = $nic.InterfaceIndex; Servers = $null; Dhcp = $true }
}

function Get-AppxOverride {
    $enumeration = Get-RemovableAppxCandidate
    $candidates = @($enumeration.candidates)
    if ($candidates.Count -eq 0) { Write-Host '[OK] 未发现可移除的应用'; return $null }
    Write-Host ''
    Write-Host ("共 {0} 个候选应用 (枚举范围: {1}；已按共享白名单排除商店/运行时/计算器等核心组件):" -f `
            $candidates.Count, $enumeration.scope) -ForegroundColor Cyan
    for ($i = 0; $i -lt $candidates.Count; $i++) {
        Write-Host ("  {0,3}) {1}" -f ($i + 1), $candidates[$i].name)
    }
    Write-Host ''
    Write-Host '输入要移除的编号 (逗号分隔, 如 1,3,7)，或 all 移除全部，空=取消:' -ForegroundColor Yellow
    $pick = Read-Host '选择'
    if (-not $pick.Trim()) { return $null }
    if ($pick.Trim().ToLower() -eq 'all') {
        return @{ PackageNames = @($candidates | ForEach-Object { $_.name }) }
    }
    $names = @()
    foreach ($tok in $pick.Split(',')) {
        $idx = 0
        if ([int]::TryParse($tok.Trim(), [ref]$idx) -and $idx -ge 1 -and $idx -le $candidates.Count) {
            $names += $candidates[$idx - 1].name
        }
    }
    if ($names.Count -eq 0) { Write-Host '[!!] 无有效选择'; return $null }
    return @{ PackageNames = $names }
}

# ---------- 模块执行入口 ----------

function Invoke-ModuleApplyInteractive {
    param([Parameter(Mandatory)]$Module)
    Write-Header
    Write-Host ("模块: {0}  {1}" -f $Module.id, $Module.name) -ForegroundColor Cyan
    Write-Host ("说明: {0}" -f $Module.desc)
    Write-Line '-'
    if ($Module.locked) {
        Write-Host '[锁定] 此功能无法保证完全可逆，执行器不会运行它。' -ForegroundColor Red
        Read-Host '按回车返回'
        return
    }
    if (-not (Confirm-IfNeeded -Module $Module)) { return }
    $overrides = @()
    foreach ($op in @($Module.ops)) {
        if ($op.type -eq 'dns') {
            $o = Get-DnsOverride -DnsOp $op
            if ($null -eq $o) { return }
            $overrides += $o
        } elseif ($op.type -eq 'appxBackground') {
            if ($op.patterns) {
                $names = @()
                foreach ($pattern in @($op.patterns)) {
                    $names += @(Get-AppxPackage -Name $pattern -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
                }
                $overrides += @{ PackageNames = @($names | Sort-Object -Unique) }
            } else {
                $o = Get-AppxOverride
                if ($null -eq $o) { return }
                $overrides += $o
            }
        }
    }
    $r = Invoke-ModuleApply -Module $Module -OpOverrides $overrides
    Show-OpResults -Results $r.Results -Title ("{0} {1} 已执行" -f $Module.id, $Module.name)
}

function Invoke-ModuleRollbackInteractive {
    param([Parameter(Mandatory)]$Module)
    Write-Header
    Write-Host ("回滚: {0} {1}" -f $Module.id, $Module.name) -ForegroundColor Yellow
    $r = Invoke-ModuleRollback -Module $Module
    if ($r.Detail) {
        Write-Host ("[!!] {0}" -f $r.Detail) -ForegroundColor Yellow
        Read-Host '按回车返回'
        return
    }
    Show-OpResults -Results $r.Results -Title ("{0} {1} 已回滚" -f $Module.id, $Module.name)
}

# ---------- 分类页 ----------

function Show-CategoryPage {
    param([Parameter(Mandatory)]$Category)
    while ($true) {
        $mods = Get-ModulesByCategory -Modules $script:Modules -Category $Category.id
        Write-Header
        Write-Host ("{0}  ({1})  -  {2}" -f $Category.name, $Category.id, $Category.desc) -ForegroundColor Cyan
        Write-Line '-'
        for ($i = 0; $i -lt $mods.Count; $i++) {
            $m = $mods[$i]
            $st = Get-StatusTag -Module $m
            Write-Host -NoNewline ("  {0,2}) {1} " -f ($i + 1), $st.Text)
            Write-Host -NoNewline ("{0,-6} {1,-28} " -f $m.id, $m.name) -ForegroundColor White
            $riskColor = 'DarkGray'; if ($m.risk -eq 'medium') { $riskColor = 'Yellow' }; if ($m.risk -eq 'high') { $riskColor = 'Red' }
            Write-Host (Get-RiskTag -Module $m) -ForegroundColor $riskColor
        }
        Write-Host ''
        Write-Host '  a) 应用本分类全部模块      r) 回滚本分类(最近一次应用)      b) 返回'
        $pick = Read-MenuChoice
        if ($pick -eq 'b' -or $pick -eq '') { return }
        if ($pick -eq 'a') {
            $applicable = @($mods | Where-Object {
                (Test-ModuleCondition -Module $_).Ok -and
                -not $_.needConfirm -and -not $_.locked -and -not $_.readOnly -and
                @($_.ops | Where-Object { $_.interactive }).Count -eq 0 -and
                @($_.ops | Where-Object { $_.type -eq 'restorePoint' }).Count -eq 0
            })
            Write-Host '批量模式只执行非交互、非高风险、可逆模块；其余必须逐项确认。' -ForegroundColor Yellow
            if ($applicable.Count -eq 0) { Read-Host '没有可安全批量执行的模块，按回车返回'; continue }
            if (-not (Confirm-RestorePointBeforeBatch)) { continue }
            $allResults = @()
            foreach ($m in $applicable) {
                Write-Host ("  执行 {0} {1}..." -f $m.id, $m.name) -ForegroundColor Gray
                $r = Invoke-ModuleApply -Module $m -OpOverrides @()
                $allResults += @{ Module = $m; Result = $r }
            }
            Write-Host ''
            foreach ($x in $allResults) {
                $tag = if ($x.Result.Ok) { '[OK]  ' } else { '[失败]' }
                $c = if ($x.Result.Ok) { 'Green' } else { 'Red' }
                Write-Host ("  {0} {1} {2}" -f $tag, $x.Module.id, $x.Module.name) -ForegroundColor $c
            }
            Read-Host '按回车返回'
        }
        elseif ($pick -eq 'r') {
            if (-not (Confirm-RestorePointBeforeBatch -Force)) { continue }
            foreach ($m in $mods) {
                if (Get-ModuleLastApply -ModuleId $m.id) {
                    Write-Host ("  回滚 {0} {1}..." -f $m.id, $m.name) -ForegroundColor Gray
                    $null = Invoke-ModuleRollback -Module $m
                }
            }
            Write-Host '[OK] 本分类回滚完成' -ForegroundColor Green
            Read-Host '按回车返回'
        }
        else {
            $idx = 0
            if ([int]::TryParse($pick, [ref]$idx) -and $idx -ge 1 -and $idx -le $mods.Count) {
                Show-ModulePage -Module $mods[$idx - 1]
            }
        }
    }
}

function Show-ModulePage {
    param([Parameter(Mandatory)]$Module)
    while ($true) {
        Write-Header
        $st = Get-StatusTag -Module $Module
        Write-Host ("{0}  {1}" -f $Module.id, $Module.name) -ForegroundColor Cyan
        Write-Host ("  风险: {0}    状态: {1}" -f (Get-RiskTag -Module $Module), $st.Text)
        Write-Host ("  说明: {0}" -f $Module.desc)
        Write-Line '-'
        Write-Host '  操作明细 (apply/rollback 成对声明):' -ForegroundColor DarkGray
        $i = 0
        foreach ($op in @($Module.ops)) {
            $i++
            switch ($op.type) {
                'registry'       { Write-Host ("   {0}) 注册表  {1}\{2} = {3} ({4})" -f $i, $op.path, $op.name, $op.data, $op.kind) }
                'registryAppend' { Write-Host ("   {0}) 注册表字符串追加 {1}\{2}: {3}" -f $i, $op.path, $op.name, ($op.items -join ', ')) }
                'registryEach'   { Write-Host ("   {0}) 动态注册表 {1} 下 {2} 个值" -f $i, $op.root, @($op.values).Count) }
                'service'   { Write-Host ("   {0}) 服务    {1} -> {2}{3}" -f $i, $op.name, $op.startup, $(if ($op.optional) { ' (可选)' })) }
                'task'      { Write-Host ("   {0}) 计划任务 {1}{2}" -f $i, $op.path, $op.task) }
                'command'   { $rb = if ($op.rollback) { '有' } else { '无' }; Write-Host ("   {0}) 命令    {1} (还原命令: {2})" -f $i, $op.apply, $rb) }
                'fsutil'       { Write-Host ("   {0}) NTFS 行为 {1} -> {2}" -f $i, $op.name, $op.data) }
                'powercfg'     { Write-Host ("   {0}) 电源值  {1}/{2} = {3}" -f $i, $op.subgroup, $op.setting, $op.data) }
                'powerplan'    { Write-Host ("   {0}) 电源计划 -> {1}" -f $i, $op.target) }
                'restorePoint' { Write-Host ("   {0}) 创建系统还原点" -f $i) }
                'dns'          { Write-Host ("   {0}) DNS 切换 (交互式)" -f $i) }
                'appxBackground' { Write-Host ("   {0}) AppX 后台限制{1}" -f $i, $(if ($op.patterns) { ' (' + ($op.patterns -join '/') + ')' } else { ' (交互式勾选)' })) }
                'locked'       { Write-Host ("   {0}) [锁定] {1}" -f $i, $op.name) -ForegroundColor Red }
            }
        }
        Write-Host ''
        Write-Host '  a) 应用(Apply)   r) 回滚(Rollback)   b) 返回'
        $pick = Read-MenuChoice
        switch ($pick) {
            'a' { Invoke-ModuleApplyInteractive -Module $Module }
            'r' { Invoke-ModuleRollbackInteractive -Module $Module }
            'b' { return }
        }
    }
}

# ---------- 回滚中心 ----------

function Show-RollbackCenter {
    while ($true) {
        Write-Header
        Write-Host '回滚中心 (按变更账本精确还原)' -ForegroundColor Cyan
        Write-Line '-'
        $entries = @(Get-Journal)
        $active = @($entries | Where-Object {
            $hasChanges = if ($_.PSObject.Properties['hasChanges']) { [bool]$_.hasChanges } else { [bool]$_.ok }
            $_.action -eq 'apply' -and $hasChanges -and -not $_.reverted
        })
        if ($active.Count -eq 0) {
            Write-Host '  (空) 没有待还原的变更。' -ForegroundColor DarkGray
            Read-Host '按回车返回'; return
        }
        $seen = @{}
        $i = 0
        $pending = @()
        foreach ($e in $active) {
            if ($seen.ContainsKey($e.module)) { continue }
            $seen[$e.module] = $true
            $i++
            $pending += $e
            Write-Host ("  {0,2}) {1}  最后应用: {2}  操作数: {3}" -f $i, $e.module, $e.ts, @($e.ops).Count)
        }
        Write-Host ''
        Write-Host '  a) 全部回滚   编号=单独回滚   b) 返回'
        $pick = Read-MenuChoice
        if ($pick -eq 'b' -or $pick -eq '') { return }
        if ($pick -eq 'a') {
            foreach ($e in $pending) {
                $m = Get-ModuleById -Modules $script:Modules -Id $e.module
                if ($m) {
                    Write-Host ("  回滚 {0}..." -f $e.module) -ForegroundColor Gray
                    $r = Invoke-ModuleRollback -Module $m
                    if (-not $r.Ok) { Write-Host ("  [!!] {0} 回滚存在失败项" -f $e.module) -ForegroundColor Yellow }
                }
            }
            Write-Host '[OK] 全部回滚完成' -ForegroundColor Green
            Read-Host '按回车返回'
        }
        else {
            $idx = 0
            if ([int]::TryParse($pick, [ref]$idx) -and $idx -ge 1 -and $idx -le $pending.Count) {
                $m = Get-ModuleById -Modules $script:Modules -Id $pending[$idx - 1].module
                if ($m) { Invoke-ModuleRollbackInteractive -Module $m }
            }
        }
    }
}

# ---------- 配置预设 ----------

function Show-ProfilesPage {
    while ($true) {
        Write-Header
        Write-Host '配置预设 (一键应用一组模块)' -ForegroundColor Cyan
        Write-Line '-'
        for ($i = 0; $i -lt $script:Profiles.Count; $i++) {
            $p = $script:Profiles[$i]
            Write-Host ("  {0}) {1}  [{2} 个模块]" -f ($i + 1), $p.name, @($p.modules).Count)
            Write-Host ("      {0}" -f $p.desc) -ForegroundColor DarkGray
        }
        Write-Host '  b) 返回'
        $pick = Read-MenuChoice
        if ($pick -eq 'b' -or $pick -eq '') { return }
        $idx = 0
        if ([int]::TryParse($pick, [ref]$idx) -and $idx -ge 1 -and $idx -le $script:Profiles.Count) {
            $p = $script:Profiles[$idx - 1]
            if (-not (Confirm-RestorePointBeforeBatch)) { continue }
            foreach ($mid in @($p.modules)) {
                $m = Get-ModuleById -Modules $script:Modules -Id $mid
                if (-not $m) { Write-Host ("  [!!] 模块 {0} 不存在" -f $mid) -ForegroundColor Red; continue }
                if (-not (Test-ModuleCondition -Module $m).Ok) { Write-Host ("  [跳过] {0} {1} (条件不满足)" -f $m.id, $m.name) -ForegroundColor DarkYellow; continue }
                if ($m.needConfirm -or $m.locked -or $m.readOnly -or @($m.ops | Where-Object { $_.interactive }).Count -gt 0) {
                    Write-Host ("  [跳过] {0} {1} (需逐项处理)" -f $m.id, $m.name) -ForegroundColor DarkYellow
                    continue
                }
                Write-Host ("  执行 {0} {1}..." -f $m.id, $m.name) -ForegroundColor Gray
                $r = Invoke-ModuleApply -Module $m -OpOverrides @()
                $tag = if ($r.Ok) { '[OK]  ' } else { '[失败]' }
                $c = if ($r.Ok) { 'Green' } else { 'Red' }
                Write-Host ("  {0} {1} {2}" -f $tag, $m.id, $m.name) -ForegroundColor $c
            }
            Read-Host '按回车返回'
        }
    }
}

# ---------- 主菜单 ----------

function Start-MainMenu {
    param($Modules, $Categories, $Profiles, [string]$ToolRoot, [string]$LogsDir, [string]$StateDir)
    $script:Modules = $Modules
    $script:Categories = $Categories
    $script:Profiles = $Profiles
    $script:ToolRoot = $ToolRoot
    $script:LogsDir = if ($LogsDir) { $LogsDir } else { Join-Path $ToolRoot 'logs' }
    $script:StateDir = if ($StateDir) { $StateDir } else { Join-Path $ToolRoot 'state' }

    while ($true) {
        Write-Header
        for ($i = 0; $i -lt $Categories.Count; $i++) {
            $cat = $Categories[$i]
            $count = @(Get-ModulesByCategory -Modules $Modules -Category $cat.id).Count
            Write-Host ("  {0,2}) {1,-22} ({2})  {3} 个模块" -f ($i + 1), $cat.name, $cat.id, $count)
        }
        Write-Host ''
        Write-Host '  F) 配置预设 (一键应用)'
        Write-Host '  R) 回滚中心 (按账本还原)'
        Write-Host '  P) 创建系统还原点'
        Write-Host '  V) 运行只读兼容性预检'
        Write-Host '  Q) 退出'
        $pick = Read-MenuChoice
        switch ($pick) {
            'q' { return }
            'r' { Show-RollbackCenter }
            'v' {
                $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
                $reportPath = Join-Path $script:LogsDir "preflight-$stamp.json"
                Write-Host '正在执行只读预检，不会修改系统...' -ForegroundColor Gray
                $report = Invoke-ToolPreflight -Modules $script:Modules -Categories $script:Categories -ReportPath $reportPath
                Show-PreflightSummary -Report $report
                Write-Host ("  报告: {0}" -f $reportPath) -ForegroundColor DarkGray
                Read-Host '按回车返回'
            }
            'p' {
                $r = New-ToolRestorePoint -Description 'BaiWindowsTools 手动创建'
                Write-Host ''
                if ($r.Ok) { Write-Host ("[OK] {0}" -f $r.Detail) -ForegroundColor Green; $script:RestorePointCreatedThisSession = $true }
                else { Write-Host ("[!!] {0}" -f $r.Detail) -ForegroundColor Red }
                Read-Host '按回车返回'
            }
            'f' { Show-ProfilesPage }
            default {
                $idx = 0
                if ([int]::TryParse($pick, [ref]$idx) -and $idx -ge 1 -and $idx -le $Categories.Count) {
                    Show-CategoryPage -Category $Categories[$idx - 1]
                }
            }
        }
    }
}

Export-ModuleMember -Function Start-MainMenu
