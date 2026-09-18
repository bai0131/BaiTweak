#Requires -Version 5.1
<#
.SYNOPSIS
    构建发布版并打包安装程序，同时校验产物确实是当前代码。

.DESCRIPTION
    这个脚本存在的原因是一个真实事故：安装包曾经打进了旧版本的执行服务，
    因为发布目录里残留着修复前的二进制。构建产物“看起来”成功、安装也成功，
    但用户点击应用时会失败——这类错误必须在打包时就被拦住，而不是等用户遇到。

    因此除了发布与编译，它还会断言：
      * 执行服务里包含当前代码新增的诊断标记（证明不是旧二进制）
      * 关键脚本（engine-api / engine-exec / lib 模块）都已进入暂存目录
      * 安装包生成成功

.PARAMETER SkipInstaller
    只做发布与资产暂存，不编译安装包。
#>
[CmdletBinding()]
param(
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publishApp = Join-Path $root 'publish\app'
$publishEngine = Join-Path $root 'publish\engine'
$stage = Join-Path $root 'publish\stage'
$installerScript = Join-Path $root 'installer\Inno\BaiWindowsTools.iss'
$iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'

function Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }
function Fail([string]$Text) { throw "BUILD FAILED: $Text" }

Step '发布界面（自包含 win-x64）'
& dotnet publish (Join-Path $root 'src\BaiWindowsTools.App\BaiWindowsTools.App.csproj') `
    -c Release -r win-x64 --self-contained true -o $publishApp | Out-Null
if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish (App) 失败' }

Step '发布执行服务（自包含 win-x64）'
& dotnet publish (Join-Path $root 'src\BaiWindowsTools.EngineHost\BaiWindowsTools.EngineHost.csproj') `
    -c Release -r win-x64 --self-contained true -o $publishEngine | Out-Null
if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish (EngineHost) 失败' }

Step '校验执行服务不是旧二进制'
# 判据一：产物必须晚于源码。这直接针对真实发生过的事故——发布目录里残留着修复前的二进制。
$hostDll = Join-Path $publishEngine 'BaiWindowsTools.EngineHost.dll'
if (-not (Test-Path $hostDll)) { Fail "未找到 $hostDll" }

$newestSource = Get-ChildItem (Join-Path $root 'src\BaiWindowsTools.EngineHost') -Recurse -Include '*.cs' |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
$hostBuilt = Get-Item $hostDll
if ($newestSource -and $newestSource.LastWriteTime -gt $hostBuilt.LastWriteTime) {
    Fail ("执行服务产物早于源码：产物 {0:HH:mm:ss}，源码 {1:HH:mm:ss}（{2}）" -f `
            $hostBuilt.LastWriteTime, $newestSource.LastWriteTime, $newestSource.Name)
}
Write-Host ('    产物时间 {0:HH:mm:ss} 不早于最新源码 {1:HH:mm:ss}' -f $hostBuilt.LastWriteTime, $newestSource.LastWriteTime) -ForegroundColor Green

# 判据二：确认打包的是当前项目，而不是别的程序集。
# 该字符串以 UTF-16 存放，按同样方式解码比对。
$hostText = [System.Text.Encoding]::Unicode.GetString([System.IO.File]::ReadAllBytes($hostDll))
if (-not $hostText.Contains('BaiWindowsTools-engine-host.log')) {
    Fail '执行服务里找不到当前代码的诊断标记，说明打包的可能不是本项目产物'
}
Write-Host '    执行服务包含当前代码诊断标记' -ForegroundColor Green

Step '组装暂存目录'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null
Copy-Item (Join-Path $publishApp '*') $stage -Recurse -Force

# 先建目录再复制：目标目录不存在时 Copy-Item 会静默或报错，曾导致 config 缺失。
foreach ($directory in @('engine', 'config', 'lib', 'tests', 'config\powerplans')) {
    New-Item -ItemType Directory -Path (Join-Path $stage $directory) -Force | Out-Null
}

Copy-Item (Join-Path $publishEngine '*') (Join-Path $stage 'engine') -Recurse -Force
# 注意：config 只复制其下的文件（不递归）。电源计划的 .pow 在子目录里，必须单独复制，
# 否则用户点「电源计划：AMD 专用」时会找不到文件——这类漏资产的事故以前发生过。
Copy-Item (Join-Path $root 'config\*') (Join-Path $stage 'config') -Force
Copy-Item (Join-Path $root 'config\powerplans\*.pow') (Join-Path $stage 'config\powerplans') -Force
Copy-Item (Join-Path $root 'lib\*.psm1') (Join-Path $stage 'lib') -Force
Copy-Item (Join-Path $root 'tests\*.ps1') (Join-Path $stage 'tests') -Force
foreach ($script in @('toolkit.ps1', 'engine-api.ps1', 'engine-exec.ps1')) {
    Copy-Item (Join-Path $root $script) $stage -Force
}

# 命令行入口：源码树里已有则直接复制；否则生成，保证打包脚本自成一体。
$startBat = Join-Path $root 'Start.bat'
if (Test-Path $startBat) {
    Copy-Item $startBat $stage -Force
} else {
    $batch = "@echo off`r`nchcp 65001 >nul`r`ncd /d `"%~dp0`"`r`n" +
             "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"toolkit.ps1`" %*`r`n"
    [System.IO.File]::WriteAllText((Join-Path $stage 'Start.bat'), $batch, [System.Text.Encoding]::ASCII)
}

Step '校验暂存目录完整'
$required = @(
    'BaiWindowsTools.App.exe',
    'engine\BaiWindowsTools.EngineHost.exe',
    'config\modules.json',
    'config\profiles.json',
    'config\powerplans\ryan-dedicated-amd.pow',
    'config\powerplans\ryan-dedicated-intel.pow',
    'lib\Executor.psm1',
    'lib\RestorePoint.psm1',
    'lib\Paths.psm1',
    'toolkit.ps1',
    'engine-api.ps1',
    'engine-exec.ps1'
)
foreach ($relative in $required) {
    if (-not (Test-Path (Join-Path $stage $relative))) { Fail "暂存目录缺少 $relative" }
}
Write-Host ('    暂存目录包含全部 ' + $required.Count + ' 项必需资产') -ForegroundColor Green

if ($SkipInstaller) {
    Write-Host ''
    Write-Host '跳过安装包编译（-SkipInstaller）' -ForegroundColor Yellow
    exit 0
}

Step '编译安装包'
if (-not (Test-Path $iscc)) { Fail "未找到 Inno Setup 编译器：$iscc" }
$output = & $iscc $installerScript 2>&1
$output | Select-Object -Last 2 | ForEach-Object { Write-Host ('    ' + $_) }
if ($LASTEXITCODE -ne 0) { Fail '安装包编译失败' }

$setup = Get-ChildItem (Join-Path $root 'publish\installer') -Filter '*-setup.exe' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $setup) { Fail '未找到生成的安装包' }

Write-Host ''
Write-Host ('安装包：' + $setup.FullName) -ForegroundColor Green
Write-Host ('大小：' + [math]::Round($setup.Length / 1MB, 1) + ' MB') -ForegroundColor Green
