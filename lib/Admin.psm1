# Admin.psm1 - 管理员权限检测与自动提权

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-SelfElevate {
    param([Parameter(Mandatory)][string]$ToolRoot)
    try {
        $scriptPath = Join-Path $ToolRoot 'toolkit.ps1'
        $argList = '-NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $scriptPath
        Start-Process -FilePath 'powershell.exe' -ArgumentList $argList -Verb RunAs -WorkingDirectory $ToolRoot
        return $true
    } catch {
        Write-Host ("[错误] 提权失败: {0}" -f $_.Exception.Message) -ForegroundColor Red
        return $false
    }
}

Export-ModuleMember -Function Test-IsAdmin, Invoke-SelfElevate
