# AppxPolicy.psm1 - AppX 可移除候选的统一策略
#
# 白名单是安全相关判断（误删运行时会破坏系统），因此只允许一份实现，
# 由文本界面与只读引擎 API 共同调用。

$script:AppxWhitelist = @(
    # 商店与包管理基础设施
    'Microsoft.WindowsStore', 'Microsoft.StorePurchaseApp', 'Microsoft.DesktopAppInstaller',
    # 基础应用，删除后明显影响日常使用
    'Microsoft.WindowsCalculator', 'Microsoft.WindowsNotepad', 'Microsoft.WindowsTerminal',
    'Microsoft.WindowsPhotos', 'Microsoft.SecHealthUI',
    # 运行时与依赖库，删除会破坏其他应用
    'Microsoft.VCLibs*', 'Microsoft.NET.Native*', 'Microsoft.UI.Xaml*', 'Microsoft.WindowsAppRuntime*',
    'MicrosoftWindows*',
    # 解码器扩展
    'Microsoft.HEIFImageExtension*', 'Microsoft.WebpImageExtension*', 'Microsoft.VP9VideoExtension*',
    'Microsoft.AV1VideoExtension*', 'Microsoft.RawImageExtension*', 'Microsoft.WebMediaExtensions*',
    'Microsoft.MPEG2VideoExtension*'
)

function Get-AppxWhitelist {
    <#
    .SYNOPSIS
        返回受保护的应用名模式列表。
    #>
    [CmdletBinding()]
    param()
    return $script:AppxWhitelist
}

function Test-AppxWhitelisted {
    <#
    .SYNOPSIS
        判断某个包名是否受保护（不允许作为可移除候选）。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name)
    foreach ($pattern in $script:AppxWhitelist) {
        if ($Name -like $pattern) { return $true }
    }
    return $false
}

function Get-RemovableAppxCandidate {
    <#
    .SYNOPSIS
        枚举当前可安全处理的 AppX 包：排除系统不可移除项与白名单内的关键组件。
    .NOTES
        只读取，不修改任何包。-AllUsers 需要管理员权限；非提权时回退到当前用户范围，
        并通过 scope 字段如实上报枚举范围，避免让调用方误以为看到了全部包。
    #>
    [CmdletBinding()]
    param([switch]$IncludePackageFamilyName)

    if (-not (Get-Command Get-AppxPackage -ErrorAction SilentlyContinue)) {
        throw 'AppX 查询命令不可用（Get-AppxPackage 缺失）'
    }

    $scope = 'AllUsers'
    $all = @()
    try {
        $all = @(Get-AppxPackage -AllUsers -ErrorAction Stop)
    } catch {
        $scope = 'CurrentUser'
        $all = @(Get-AppxPackage -ErrorAction Stop)
    }

    $candidates = @($all |
        Where-Object { -not $_.NonRemovable } |
        Sort-Object Name -Unique |
        Where-Object { -not (Test-AppxWhitelisted -Name $_.Name) })

    $result = foreach ($package in $candidates) {
        $entry = [ordered]@{
            name        = $package.Name
            isProtected = $false
        }
        if ($IncludePackageFamilyName) { $entry.packageFamilyName = [string]$package.PackageFamilyName }
        [pscustomobject]$entry
    }

    return [pscustomobject]@{
        scope      = $scope
        candidates = @($result)
    }
}

Export-ModuleMember -Function Get-AppxWhitelist, Test-AppxWhitelisted, Get-RemovableAppxCandidate
