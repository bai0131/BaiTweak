use crate::engine::system::run_hidden;
use anyhow::{anyhow, Result};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WifiCredential {
    pub ssid: String,
    pub auth: String,
    pub password: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HardwareDetails {
    pub motherboard: String,
    pub bios: String,
    pub gpus: Vec<String>,
    pub memory_modules: Vec<String>,
    pub battery: Option<BatteryHealth>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BatteryHealth {
    pub name: String,
    pub charge_percent: u32,
    pub design_capacity_mwh: u64,
    pub full_charged_mwh: u64,
    pub health_percent: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FileLockProcess {
    pub pid: u32,
    pub name: String,
    pub path: String,
}

pub fn list_wifi_passwords() -> Result<Vec<WifiCredential>> {
    let ps = r#"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$profiles = netsh wlan show profiles | Select-String ':\s+(.+)$' | ForEach-Object { $_.Matches[0].Groups[1].Value.Trim() }
$res = foreach ($p in $profiles) {
  $detail = netsh wlan show profile name="$p" key=clear
  $auth = ($detail | Select-String '(Authentication|身份验证)\s*:\s*(.+)$' | Select-Object -First 1)
  $key  = ($detail | Select-String '(Key Content|关键内容)\s*:\s*(.+)$' | Select-Object -First 1)
  [pscustomobject]@{
    ssid = $p
    auth = if ($auth) { $auth.Matches[0].Groups[2].Value.Trim() } else { '未知' }
    password = if ($key) { $key.Matches[0].Groups[2].Value.Trim() } else { '(无密码或企业认证)' }
  }
}
@($res) | ConvertTo-Json -Compress
"#;
    let (code, out, err) = run_hidden(
        "powershell.exe",
        &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps],
    )?;
    if code != 0 {
        return Err(anyhow!("读取 Wi-Fi 配置失败: {}", err.trim()));
    }
    let trimmed = out.trim();
    if trimmed.is_empty() || trimmed == "null" {
        return Ok(Vec::new());
    }
    if trimmed.starts_with('{') {
        let one: WifiCredential = serde_json::from_str(trimmed)?;
        Ok(vec![one])
    } else {
        let list: Vec<WifiCredential> = serde_json::from_str(trimmed)?;
        Ok(list)
    }
}

pub fn get_hardware_details() -> Result<HardwareDetails> {
    let ps = r#"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$bb = Get-CimInstance Win32_BaseBoard -ErrorAction SilentlyContinue | Select-Object -First 1
$bios = Get-CimInstance Win32_BIOS -ErrorAction SilentlyContinue | Select-Object -First 1
$gpus = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
$mems = @(Get-CimInstance Win32_PhysicalMemory -ErrorAction SilentlyContinue | ForEach-Object {
  "$([math]::Round($_.Capacity/1GB))GB $($_.Speed)MHz $($_.Manufacturer)".Trim()
})
$batObj = $null
$bat = Get-CimInstance Win32_Battery -ErrorAction SilentlyContinue | Select-Object -First 1
if ($bat) {
  $static = Get-CimInstance -Namespace root\wmi -ClassName BatteryStaticData -ErrorAction SilentlyContinue | Select-Object -First 1
  $full = Get-CimInstance -Namespace root\wmi -ClassName BatteryFullChargedCapacity -ErrorAction SilentlyContinue | Select-Object -First 1
  $design = if ($static -and [uint64]$static.DesignedCapacity -gt 0) { [uint64]$static.DesignedCapacity } elseif ($bat.DesignCapacity) { [uint64]$bat.DesignCapacity } else { 0 }
  $fullCap = if ($full) { [uint64]$full.FullChargedCapacity } else { 0 }
  $health = if ($design -gt 0 -and $fullCap -gt 0) { [math]::Round(($fullCap / $design) * 100.0, 1) } else { 0.0 }
  $batObj = [pscustomobject]@{
    name = [string]$bat.Name
    chargePercent = [uint32]$bat.EstimatedChargeRemaining
    designCapacityMwh = $design
    fullChargedMwh = $fullCap
    healthPercent = $health
  }
}
[pscustomobject]@{
  motherboard = if ($bb) { "$($bb.Manufacturer) $($bb.Product)".Trim() } else { "未知" }
  bios = if ($bios) { "$($bios.Manufacturer) $($bios.SMBIOSBIOSVersion)".Trim() } else { "未知" }
  gpus = $gpus
  memoryModules = $mems
  battery = $batObj
} | ConvertTo-Json -Depth 4 -Compress
"#;
    let (code, out, err) = run_hidden(
        "powershell.exe",
        &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps],
    )?;
    if code != 0 {
        return Err(anyhow!("查询硬件详情失败: {}", err.trim()));
    }
    let details: HardwareDetails = serde_json::from_str(out.trim())?;
    Ok(details)
}

pub fn find_file_locks(target_path: &str) -> Result<Vec<FileLockProcess>> {
    let escaped = target_path.replace('\'', "''");
    let ps = format!(
        r#"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$code = @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class RmLockHelper {{
  [StructLayout(LayoutKind.Sequential)] struct RM_UNIQUE_PROCESS {{ public int dwProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime; }}
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct RM_PROCESS_INFO {{
    public RM_UNIQUE_PROCESS Process;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
    public int ApplicationType; public uint AppStatus; public uint TSSessionId;
    [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
  }}
  [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);
  [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications, IntPtr rgApplications, uint nServices, string[] rgsServiceNames);
  [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[] rgAffectedApps, ref uint lpdwRebootReasons);
  [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint pSessionHandle);
  public static int[] FindPids(string path) {{
    uint handle; if (RmStartSession(out handle, 0, Guid.NewGuid().ToString()) != 0) return new int[0];
    try {{
      if (RmRegisterResources(handle, 1, new[] {{ path }}, 0, IntPtr.Zero, 0, null) != 0) return new int[0];
      uint needed = 0, count = 0, reason = 0;
      int res = RmGetList(handle, out needed, ref count, null, ref reason);
      if (res == 234 && needed > 0) {{
        var infos = new RM_PROCESS_INFO[needed]; count = needed;
        if (RmGetList(handle, out needed, ref count, infos, ref reason) == 0) {{
          var pids = new List<int>();
          for (int i = 0; i < count; i++) pids.Add(infos[i].Process.dwProcessId);
          return pids.ToArray();
        }}
      }}
      return new int[0];
    }} finally {{ RmEndSession(handle); }}
  }}
}}
"@
Add-Type -TypeDefinition $code -ErrorAction SilentlyContinue
$pids = [RmLockHelper]::FindPids('{escaped}')
$res = foreach ($p in $pids) {{
  $proc = Get-Process -Id $p -ErrorAction SilentlyContinue
  [pscustomobject]@{{
    pid = [uint32]$p
    name = if ($proc) {{ $proc.ProcessName }} else {{ "PID $p" }}
    path = if ($proc -and $proc.Path) {{ $proc.Path }} else {{ "" }}
  }}
}}
@($res) | ConvertTo-Json -Compress
"#
    );
    let (code, out, err) = run_hidden(
        "powershell.exe",
        &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", &ps],
    )?;
    if code != 0 {
        return Err(anyhow!("检测文件占用失败: {}", err.trim()));
    }
    let trimmed = out.trim();
    if trimmed.is_empty() || trimmed == "null" {
        return Ok(Vec::new());
    }
    if trimmed.starts_with('{') {
        let one: FileLockProcess = serde_json::from_str(trimmed)?;
        Ok(vec![one])
    } else {
        Ok(serde_json::from_str(trimmed)?)
    }
}

pub fn kill_process_by_pid(pid: u32) -> Result<String> {
    let pid_str = pid.to_string();
    let (code, _, err) = run_hidden("taskkill", &["/F", "/PID", &pid_str])?;
    if code == 0 {
        Ok(format!("已结束进程 PID {}", pid))
    } else {
        Err(anyhow!("结束进程失败: {}", err.trim()))
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateCheckResult {
    pub current_version: String,
    pub latest_version: String,
    pub has_update: bool,
    pub release_notes: String,
    pub download_url: String,
    pub published_at: String,
}

fn parse_semver(v: &str) -> (u64, u64, u64) {
    let clean = v.trim().trim_start_matches(['v', 'V']);
    let mut parts = clean.split('.').map(|s| {
        s.chars()
            .take_while(|c| c.is_ascii_digit())
            .collect::<String>()
            .parse::<u64>()
            .unwrap_or(0)
    });
    (
        parts.next().unwrap_or(0),
        parts.next().unwrap_or(0),
        parts.next().unwrap_or(0),
    )
}

pub fn check_github_update(repo: &str) -> Result<UpdateCheckResult> {
    let clean_repo = repo.trim().trim_matches('/');
    if !clean_repo.contains('/') || clean_repo.contains(' ') {
        return Err(anyhow!("仓库格式应为「用户名/仓库名」，例如 Bai/BaiTweak"));
    }
    let url = format!("https://api.github.com/repos/{}/releases/latest", clean_repo);
    let (code, out, err) = run_hidden(
        "curl.exe",
        &[
            "-sSL",
            "--max-time",
            "12",
            "-H",
            "User-Agent: BaiTweak",
            "-H",
            "Accept: application/vnd.github+json",
            &url,
        ],
    )?;
    if code != 0 || out.trim().is_empty() {
        return Err(anyhow!("无法连接到 GitHub 更新服务器: {}", err.trim()));
    }

    let val: serde_json::Value =
        serde_json::from_str(out.trim()).map_err(|_| anyhow!("解析更新响应失败"))?;
    if let Some(msg) = val.get("message").and_then(|v| v.as_str()) {
        if msg.eq_ignore_ascii_case("Not Found") {
            return Err(anyhow!(
                "未找到仓库「{}」或该仓库尚未发布任何 Release",
                clean_repo
            ));
        }
        return Err(anyhow!("GitHub 返回错误: {}", msg));
    }

    let current_version = env!("CARGO_PKG_VERSION").to_string();
    let tag = val
        .get("tag_name")
        .and_then(|v| v.as_str())
        .unwrap_or(&current_version);
    let latest_version = tag.trim_start_matches(['v', 'V']).to_string();
    let has_update = parse_semver(&latest_version) > parse_semver(&current_version);
    let release_notes = val
        .get("body")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let published_at = val
        .get("published_at")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let html_url = val
        .get("html_url")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();

    let asset_url = val
        .get("assets")
        .and_then(|v| v.as_array())
        .and_then(|arr| {
            arr.iter().find_map(|a| {
                let name = a.get("name")?.as_str()?.to_lowercase();
                if name.ends_with(".exe") || name.ends_with(".zip") {
                    a.get("browser_download_url")?.as_str().map(|s| s.to_string())
                } else {
                    None
                }
            })
        });

    Ok(UpdateCheckResult {
        current_version,
        latest_version,
        has_update,
        release_notes,
        download_url: asset_url.unwrap_or(html_url),
        published_at,
    })
}

pub fn open_external_url(url: &str) -> Result<String> {
    let trimmed = url.trim();
    if !trimmed.starts_with("https://") && !trimmed.starts_with("http://") {
        return Err(anyhow!("仅允许打开 http/https 链接"));
    }
    let _ = run_hidden("cmd.exe", &["/C", "start", "", trimmed])?;
    Ok("已在默认浏览器中打开链接".to_string())
}
