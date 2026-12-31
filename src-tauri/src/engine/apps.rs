use crate::engine::system::run_hidden;
use anyhow::{anyhow, Result};
use serde::{Deserialize, Serialize};
use winreg::enums::*;
use winreg::RegKey;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StartupItem {
    pub id: String,
    pub name: String,
    pub command: String,
    pub scope: String, // "HKCU" | "HKLM"
    pub enabled: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WingetPackage {
    pub id: String,
    pub name: String,
    pub category: String,
    pub desc: String,
}

pub fn list_startup_items() -> Vec<StartupItem> {
    let mut items = Vec::new();
    let targets = [
        ("HKCU", HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Run", true),
        ("HKLM", HKEY_LOCAL_MACHINE, r"Software\Microsoft\Windows\CurrentVersion\Run", true),
        ("HKCU", HKEY_CURRENT_USER, r"Software\BaiTweak\DisabledRun", false),
        ("HKLM", HKEY_LOCAL_MACHINE, r"Software\BaiTweak\DisabledRun", false),
    ];

    for (scope, hive, subkey, enabled) in targets {
        let root = RegKey::predef(hive);
        if let Ok(key) = root.open_subkey_with_flags(subkey, KEY_READ) {
            for (name, val) in key.enum_values().flatten() {
                let u16s: Vec<u16> = val
                    .bytes
                    .chunks_exact(2)
                    .map(|c| u16::from_le_bytes([c[0], c[1]]))
                    .collect();
                let cmd = String::from_utf16_lossy(&u16s)
                    .trim_end_matches('\0')
                    .to_string();
                items.push(StartupItem {
                    id: format!("{}:{}", scope, name),
                    name,
                    command: cmd,
                    scope: scope.to_string(),
                    enabled,
                });
            }
        }
    }
    items
}

pub fn toggle_startup_item(scope: &str, name: &str, enable: bool) -> Result<String> {
    let hive = if scope == "HKLM" {
        RegKey::predef(HKEY_LOCAL_MACHINE)
    } else {
        RegKey::predef(HKEY_CURRENT_USER)
    };
    let active_path = r"Software\Microsoft\Windows\CurrentVersion\Run";
    let disabled_path = r"Software\BaiTweak\DisabledRun";

    let (src_path, dst_path) = if enable {
        (disabled_path, active_path)
    } else {
        (active_path, disabled_path)
    };

    let src = hive
        .open_subkey_with_flags(src_path, KEY_READ | KEY_SET_VALUE)
        .map_err(|_| anyhow!("未找到启动项来源键"))?;
    let val: String = src.get_value(name)?;

    let dst = match hive.open_subkey_with_flags(dst_path, KEY_SET_VALUE) {
        Ok(k) => k,
        Err(_) => hive.create_subkey(dst_path)?.0,
    };
    dst.set_value(name, &val)?;
    src.delete_value(name)?;

    Ok(format!(
        "启动项「{}」已{}",
        name,
        if enable { "启用" } else { "禁用（已保留备份，可随时恢复）" }
    ))
}

pub fn curated_winget_packages() -> Vec<WingetPackage> {
    vec![
        WingetPackage { id: "7zip.7zip".into(), name: "7-Zip".into(), category: "实用工具".into(), desc: "轻量开源高压缩率解压工具".into() },
        WingetPackage { id: "voidtools.Everything".into(), name: "Everything".into(), category: "实用工具".into(), desc: "毫秒级本地文件搜索神器".into() },
        WingetPackage { id: "Microsoft.PowerToys".into(), name: "PowerToys".into(), category: "实用工具".into(), desc: "微软官方效率增强套件".into() },
        WingetPackage { id: "Google.Chrome".into(), name: "Google Chrome".into(), category: "浏览器".into(), desc: "主流浏览器".into() },
        WingetPackage { id: "Mozilla.Firefox".into(), name: "Firefox".into(), category: "浏览器".into(), desc: "开源隐私浏览器".into() },
        WingetPackage { id: "VideoLAN.VLC".into(), name: "VLC 播放器".into(), category: "影音".into(), desc: "全格式开源视频播放器".into() },
        WingetPackage { id: "Microsoft.VisualStudioCode".into(), name: "VS Code".into(), category: "开发".into(), desc: "轻量代码编辑器".into() },
        WingetPackage { id: "Git.Git".into(), name: "Git".into(), category: "开发".into(), desc: "分布式版本控制工具".into() },
        WingetPackage { id: "Microsoft.VCRedist.2015+.x64".into(), name: "VC++ 2015-2022 运行库".into(), category: "运行库".into(), desc: "游戏与软件必备运行库 (x64)".into() },
        WingetPackage { id: "Valve.Steam".into(), name: "Steam".into(), category: "游戏".into(), desc: "主流 PC 游戏平台".into() },
    ]
}

pub fn winget_install(package_id: &str) -> Result<String> {
    let (code, out, err) = run_hidden(
        "winget",
        &[
            "install",
            "--id",
            package_id,
            "-e",
            "--silent",
            "--accept-package-agreements",
            "--accept-source-agreements",
        ],
    )?;
    if code == 0 {
        Ok(format!("已安装 {}", package_id))
    } else {
        Err(anyhow!(
            "安装 {} 失败（退出码 {}）: {} {}",
            package_id,
            code,
            out.trim(),
            err.trim()
        ))
    }
}

pub fn winget_upgrade_all() -> Result<String> {
    let (code, out, err) = run_hidden(
        "winget",
        &[
            "upgrade",
            "--all",
            "--silent",
            "--accept-package-agreements",
            "--accept-source-agreements",
        ],
    )?;
    Ok(format!("批量升级结束（退出码 {}）\n{}\n{}", code, out.trim(), err.trim()))
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstalledSoftware {
    pub name: String,
    pub version: String,
    pub publisher: String,
    pub uninstall_string: String,
    pub scope: String,
}

pub fn list_installed_software() -> Vec<InstalledSoftware> {
    let paths = [
        ("HKLM64", HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        ("HKLM32", HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        ("HKCU", HKEY_CURRENT_USER, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    ];
    let mut list = Vec::new();
    let mut seen = std::collections::HashSet::new();

    for (scope, hive, sub) in paths {
        let root = RegKey::predef(hive);
        let Ok(parent) = root.open_subkey_with_flags(sub, KEY_READ) else {
            continue;
        };
        for key_name in parent.enum_keys().flatten() {
            let Ok(k) = parent.open_subkey_with_flags(&key_name, KEY_READ) else {
                continue;
            };
            let Ok(name) = k.get_value::<String, _>("DisplayName") else {
                continue;
            };
            let name = name.trim().to_string();
            if name.is_empty() || !seen.insert(name.clone()) {
                continue;
            }
            let uninstall: String = k
                .get_value("QuietUninstallString")
                .or_else(|_| k.get_value("UninstallString"))
                .unwrap_or_default();
            if uninstall.is_empty() {
                continue;
            }
            let version: String = k.get_value("DisplayVersion").unwrap_or_default();
            let publisher: String = k.get_value("Publisher").unwrap_or_default();
            list.push(InstalledSoftware {
                name,
                version,
                publisher,
                uninstall_string: uninstall,
                scope: scope.to_string(),
            });
        }
    }
    list.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
    list
}

pub fn run_uninstall_command(uninstall_string: &str) -> Result<String> {
    let (code, out, err) = run_hidden("cmd.exe", &["/C", uninstall_string])?;
    if code == 0 {
        Ok("卸载程序已执行完成".to_string())
    } else {
        Ok(format!("卸载程序退出（代码 {}）{} {}", code, out.trim(), err.trim()))
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UwpAppItem {
    pub name: String,
    pub package_full_name: String,
    pub package_family_name: String,
}

const UWP_PROTECTED_PREFIXES: &[&str] = &[
    "Microsoft.WindowsStore",
    "Microsoft.StorePurchaseApp",
    "Microsoft.WindowsCalculator",
    "Microsoft.WindowsTerminal",
    "Microsoft.VCLibs",
    "Microsoft.UI.Xaml",
    "Microsoft.NET.Native",
    "Microsoft.WindowsAppRuntime",
    "Microsoft.DesktopAppInstaller",
    "Microsoft.SecHealthUI",
    "Microsoft.ShellExperienceHost",
    "Microsoft.StartMenuExperienceHost",
    "Microsoft.ScreenSketch",
    "Microsoft.WindowsNotepad",
];

pub fn list_removable_uwp_apps() -> Result<Vec<UwpAppItem>> {
    let ps = r#"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$apps = Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.NonRemovable -and $_.SignatureKind -ne 'System' } |
  Select-Object @{n='name';e={$_.Name}}, @{n='packageFullName';e={$_.PackageFullName}}, @{n='packageFamilyName';e={$_.PackageFamilyName}}
@($apps) | ConvertTo-Json -Compress
"#;
    let (code, out, err) = run_hidden(
        "powershell.exe",
        &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps],
    )?;
    if code != 0 {
        return Err(anyhow!("获取 UWP 应用列表失败: {}", err.trim()));
    }
    let trimmed = out.trim();
    if trimmed.is_empty() || trimmed == "null" {
        return Ok(Vec::new());
    }
    let raw: Vec<UwpAppItem> = if trimmed.starts_with('{') {
        vec![serde_json::from_str(trimmed)?]
    } else {
        serde_json::from_str(trimmed)?
    };
    Ok(raw
        .into_iter()
        .filter(|a| !UWP_PROTECTED_PREFIXES.iter().any(|p| a.name.starts_with(p)))
        .collect())
}

pub fn remove_uwp_app(package_full_name: &str) -> Result<String> {
    if UWP_PROTECTED_PREFIXES
        .iter()
        .any(|p| package_full_name.starts_with(p))
    {
        return Err(anyhow!("该应用在系统核心保护白名单内，拒绝卸载"));
    }
    let ps = format!(
        "Remove-AppxPackage -Package '{}' -ErrorAction Stop",
        package_full_name.replace('\'', "''")
    );
    let (code, _, err) = run_hidden(
        "powershell.exe",
        &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", &ps],
    )?;
    if code == 0 {
        Ok(format!("已卸载 UWP 应用 {}", package_full_name))
    } else {
        Err(anyhow!("卸载失败: {}", err.trim()))
    }
}

