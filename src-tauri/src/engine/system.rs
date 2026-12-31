use crate::catalog::{CatalogModule, CatalogOperation};
use crate::engine::registry;
use crate::journal::{self, JournalEntry, OperationRecord};
use anyhow::{anyhow, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::Command;
use sysinfo::{Disks, System};

const CREATE_NO_WINDOW: u32 = 0x08000000;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SystemOverview {
    pub host_name: String,
    pub os_name: String,
    pub os_version: String,
    pub uptime_seconds: u64,
    pub cpu_brand: String,
    pub cpu_cores: usize,
    pub cpu_usage: f32,
    pub memory_used_gb: f64,
    pub memory_total_gb: f64,
    pub memory_usage: f32,
    pub disks: Vec<DiskStat>,
    pub is_admin: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DiskStat {
    pub name: String,
    pub mount_point: String,
    pub total_gb: f64,
    pub available_gb: f64,
    pub used_percent: f32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModuleRuntimeStatus {
    pub id: String,
    pub status: String, // "applied" | "partial" | "not_applied" | "unknown" | "drifted"
    pub journal_active: bool,
}

pub fn run_hidden(program: &str, args: &[&str]) -> Result<(i32, String, String)> {
    let out = Command::new(program)
        .args(args)
        .creation_flags(CREATE_NO_WINDOW)
        .output()?;
    let code = out.status.code().unwrap_or(-1);
    let stdout = String::from_utf8_lossy(&out.stdout).to_string();
    let stderr = String::from_utf8_lossy(&out.stderr).to_string();
    Ok((code, stdout, stderr))
}

pub fn is_elevated() -> bool {
    let res = run_hidden("net", &["session"]);
    matches!(res, Ok((0, _, _)))
}

pub fn get_system_overview() -> SystemOverview {
    let mut sys = System::new_all();
    sys.refresh_cpu_usage();
    std::thread::sleep(std::time::Duration::from_millis(120));
    sys.refresh_cpu_usage();
    sys.refresh_memory();

    let cpu_brand = sys
        .cpus()
        .first()
        .map(|c| c.brand().trim().to_string())
        .unwrap_or_else(|| "Unknown CPU".to_string());
    let cpu_cores = sys.cpus().len();
    let cpu_usage = sys.global_cpu_usage();

    let total_mem = sys.total_memory() as f64 / 1_073_741_824.0;
    let used_mem = sys.used_memory() as f64 / 1_073_741_824.0;
    let mem_usage = if total_mem > 0.0 {
        ((used_mem / total_mem) * 100.0) as f32
    } else {
        0.0
    };

    let disks_list = Disks::new_with_refreshed_list();
    let disks: Vec<DiskStat> = disks_list
        .iter()
        .filter(|d| d.total_space() > 0)
        .map(|d| {
            let total = d.total_space() as f64 / 1_073_741_824.0;
            let avail = d.available_space() as f64 / 1_073_741_824.0;
            let used_pct = if total > 0.0 {
                (((total - avail) / total) * 100.0) as f32
            } else {
                0.0
            };
            DiskStat {
                name: d.name().to_string_lossy().to_string(),
                mount_point: d.mount_point().to_string_lossy().to_string(),
                total_gb: (total * 10.0).round() / 10.0,
                available_gb: (avail * 10.0).round() / 10.0,
                used_percent: (used_pct * 10.0).round() / 10.0,
            }
        })
        .collect();

    SystemOverview {
        host_name: System::host_name().unwrap_or_else(|| "Windows PC".to_string()),
        os_name: System::name().unwrap_or_else(|| "Windows".to_string()),
        os_version: System::os_version().unwrap_or_default(),
        uptime_seconds: System::uptime(),
        cpu_brand,
        cpu_cores,
        cpu_usage: (cpu_usage * 10.0).round() / 10.0,
        memory_used_gb: (used_mem * 10.0).round() / 10.0,
        memory_total_gb: (total_mem * 10.0).round() / 10.0,
        memory_usage: (mem_usage * 10.0).round() / 10.0,
        disks,
        is_admin: is_elevated(),
    }
}

pub fn evaluate_module_status(
    module: &CatalogModule,
    journal_active: bool,
) -> ModuleRuntimeStatus {
    let mut checkable = 0usize;
    let mut matched = 0usize;

    for op in &module.ops {
        if op.op_type == "registry" {
            if let (Some(path), Some(name), Some(kind), Some(data)) = (
                op.extra.get("path").and_then(|v| v.as_str()),
                op.extra.get("name").and_then(|v| v.as_str()),
                op.extra.get("kind").and_then(|v| v.as_str()),
                op.extra.get("data"),
            ) {
                checkable += 1;
                if registry::check_reg_matches(path, name, kind, data) {
                    matched += 1;
                }
            }
        }
    }

    let status = if checkable == 0 {
        if journal_active {
            "applied"
        } else {
            "unknown"
        }
    } else if matched == checkable {
        "applied"
    } else if journal_active {
        // 账本记录已应用，但系统实时状态不再完全匹配 => 检测到 Windows 更新漂移！
        "drifted"
    } else if matched > 0 {
        "partial"
    } else {
        "not_applied"
    };

    ModuleRuntimeStatus {
        id: module.id.clone(),
        status: status.to_string(),
        journal_active,
    }
}

pub fn restart_explorer() -> Result<String> {
    // 安全校验：确认 AutoRestartShell 不为 0
    if let Ok(snap) = registry::read_reg_snapshot(
        "HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon",
        "AutoRestartShell",
        None,
    ) {
        if snap.data == Some(json!(0)) {
            return Err(anyhow!(
                "当前系统 AutoRestartShell=0，拒绝自动结束 explorer.exe 以防桌面无法恢复"
            ));
        }
    }
    let _ = run_hidden("taskkill", &["/F", "/IM", "explorer.exe"]);
    std::thread::sleep(std::time::Duration::from_millis(600));
    // 如果 Winlogon 未自动拉起则补拉
    let (_, list_out, _) = run_hidden("tasklist", &["/FI", "IMAGENAME eq explorer.exe"])?;
    if !list_out.to_lowercase().contains("explorer.exe") {
        let _ = Command::new("explorer.exe").spawn();
    }
    Ok("已重启资源管理器".to_string())
}

pub fn create_restore_point(desc: &str) -> Result<String> {
    let ps = format!(
        "Checkpoint-Computer -Description '{}' -RestorePointType MODIFY_SETTINGS",
        desc.replace('\'', "")
    );
    let (code, stdout, stderr) = run_hidden(
        "powershell.exe",
        &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", &ps],
    )?;
    if code == 0 {
        Ok("系统还原点创建成功".to_string())
    } else {
        Err(anyhow!(
            "创建系统还原点失败（可能系统保护未开启或被组策略禁用）: {} {}",
            stderr.trim(),
            stdout.trim()
        ))
    }
}

fn apply_single_op(
    op: &CatalogOperation,
    config_dir: &Path,
    overrides: &HashMap<String, Value>,
) -> OperationRecord {
    match op.op_type.as_str() {
        "registry" => {
            let path = op.extra.get("path").and_then(|v| v.as_str()).unwrap_or("");
            let name = op.extra.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let kind = op
                .extra
                .get("kind")
                .and_then(|v| v.as_str())
                .unwrap_or("DWord");
            let rollback_key = op
                .extra
                .get("rollbackRemoveKey")
                .and_then(|v| v.as_str());
            let interactive = op
                .extra
                .get("interactive")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let target_data = if interactive {
                overrides
                    .get(&op.operation_id)
                    .and_then(|v| v.get("data"))
                    .or_else(|| op.extra.get("data"))
            } else {
                op.extra.get("data")
            };

            let Some(data) = target_data else {
                return OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: format!("{}\\{}", path, name),
                    ok: false,
                    skipped: false,
                    message: "缺少目标数据".to_string(),
                    before: None,
                    after: None,
                };
            };

            match registry::read_reg_snapshot(path, name, rollback_key) {
                Ok(snap) => match registry::write_reg_value(path, name, kind, data) {
                    Ok(()) => OperationRecord {
                        operation_id: op.operation_id.clone(),
                        op_type: op.op_type.clone(),
                        target: format!("{}\\{}", path, name),
                        ok: true,
                        skipped: false,
                        message: format!("已写入 {} = {}", name, data),
                        before: serde_json::to_value(snap).ok(),
                        after: Some(json!({ "kind": kind, "data": data })),
                    },
                    Err(e) => OperationRecord {
                        operation_id: op.operation_id.clone(),
                        op_type: op.op_type.clone(),
                        target: format!("{}\\{}", path, name),
                        ok: false,
                        skipped: false,
                        message: e.to_string(),
                        before: serde_json::to_value(snap).ok(),
                        after: None,
                    },
                },
                Err(e) => OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: format!("{}\\{}", path, name),
                    ok: false,
                    skipped: false,
                    message: e.to_string(),
                    before: None,
                    after: None,
                },
            }
        }
        "service" => {
            let name = op.extra.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let startup = op
                .extra
                .get("startup")
                .and_then(|v| v.as_str())
                .unwrap_or("Disabled");
            let stop = op
                .extra
                .get("stop")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let optional = op
                .extra
                .get("optional")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);

            let reg_path = format!("HKLM:\\SYSTEM\\CurrentControlSet\\Services\\{}", name);
            let before_snap = registry::read_reg_snapshot(&reg_path, "Start", None).ok();
            if before_snap.as_ref().map(|s| !s.key_existed).unwrap_or(true) {
                return OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: name.to_string(),
                    ok: optional,
                    skipped: optional,
                    message: if optional {
                        format!("可选服务 {} 不存在，已跳过", name)
                    } else {
                        format!("服务 {} 不存在", name)
                    },
                    before: None,
                    after: None,
                };
            }

            let sc_start = match startup {
                "Automatic" => "auto",
                "Manual" => "demand",
                _ => "disabled",
            };
            let arg = format!("start={}", sc_start);
            let (code, _, stderr) = run_hidden("sc.exe", &["config", name, &arg])
                .unwrap_or((-1, String::new(), "sc 执行失败".to_string()));
            if stop && code == 0 {
                let _ = run_hidden("sc.exe", &["stop", name]);
            }
            OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: name.to_string(),
                ok: code == 0,
                skipped: false,
                message: if code == 0 {
                    format!("服务 {} 已设为 {}", name, startup)
                } else {
                    format!("修改服务 {} 失败: {}", name, stderr.trim())
                },
                before: before_snap.and_then(|s| serde_json::to_value(s).ok()),
                after: Some(json!({ "startup": startup, "stopped": stop })),
            }
        }
        "task" => {
            let path = op.extra.get("path").and_then(|v| v.as_str()).unwrap_or("");
            let task = op.extra.get("task").and_then(|v| v.as_str());
            let optional = op
                .extra
                .get("optional")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let optional_tasks: Vec<String> = op
                .extra
                .get("optionalTasks")
                .and_then(|v| v.as_array())
                .map(|arr| {
                    arr.iter()
                        .filter_map(|x| x.as_str().map(|s| s.to_lowercase()))
                        .collect()
                })
                .unwrap_or_default();

            if let Some(t) = task {
                let full = format!("{}{}", path, t);
                let (code, _, stderr) =
                    run_hidden("schtasks.exe", &["/Change", "/TN", &full, "/DISABLE"])
                        .unwrap_or((-1, String::new(), "schtasks 调用失败".to_string()));
                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: full.clone(),
                    ok: code == 0 || optional,
                    skipped: code != 0 && optional,
                    message: if code == 0 {
                        format!("已禁用计划任务 {}", full)
                    } else {
                        format!("禁用任务跳过/受限: {}", stderr.trim())
                    },
                    before: if code == 0 {
                        Some(json!({ "tasks": [full] }))
                    } else {
                        None
                    },
                    after: Some(json!({ "enabled": false })),
                }
            } else {
                // 整夹枚举并逐个禁用（权限受限且在 optionalTasks 声明的优雅跳过）
                let escaped = path.replace('\'', "''");
                let ps = format!(
                    "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); @(Get-ScheduledTask -TaskPath '{}' -ErrorAction SilentlyContinue | Where-Object {{ $_.State -ne 'Disabled' }} | ForEach-Object {{ $_.TaskName }}) | ConvertTo-Json -Compress",
                    escaped
                );
                let (_, out, _) = run_hidden(
                    "powershell.exe",
                    &["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", &ps],
                )
                .unwrap_or((0, String::new(), String::new()));

                let trimmed = out.trim();
                let names: Vec<String> = if trimmed.is_empty() || trimmed == "null" {
                    Vec::new()
                } else if trimmed.starts_with('"') {
                    serde_json::from_str::<String>(trimmed)
                        .map(|s| vec![s])
                        .unwrap_or_default()
                } else {
                    serde_json::from_str::<Vec<String>>(trimmed).unwrap_or_default()
                };

                let mut disabled_full = Vec::new();
                let mut skipped_opt = Vec::new();
                let mut hard_failed = Vec::new();

                for name in names {
                    let full = format!("{}{}", path, name);
                    let (c, _, _) =
                        run_hidden("schtasks.exe", &["/Change", "/TN", &full, "/DISABLE"])
                            .unwrap_or((-1, String::new(), String::new()));
                    if c == 0 {
                        disabled_full.push(full);
                    } else if optional_tasks.contains(&name.to_lowercase()) || optional {
                        skipped_opt.push(name);
                    } else {
                        hard_failed.push(name);
                    }
                }

                let ok = hard_failed.is_empty();
                let skipped = disabled_full.is_empty() && ok;
                let msg = if !hard_failed.is_empty() {
                    format!(
                        "已禁用 {} 个；失败: {}",
                        disabled_full.len(),
                        hard_failed.join(", ")
                    )
                } else if disabled_full.is_empty() {
                    if skipped_opt.is_empty() {
                        "该任务夹下无可禁用任务（已全部禁用或不存在）".to_string()
                    } else {
                        format!(
                            "跳过系统受保护任务: {}",
                            skipped_opt.join(", ")
                        )
                    }
                } else if skipped_opt.is_empty() {
                    format!("已禁用 {} 个计划任务", disabled_full.len())
                } else {
                    format!(
                        "已禁用 {} 个任务；跳过受保护任务: {}",
                        disabled_full.len(),
                        skipped_opt.join(", ")
                    )
                };

                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: path.to_string(),
                    ok,
                    skipped,
                    message: msg,
                    before: if disabled_full.is_empty() {
                        None
                    } else {
                        Some(json!({ "tasks": disabled_full }))
                    },
                    after: Some(json!({ "disabledCount": disabled_full.len() })),
                }
            }
        }
        "registryAppend" => {
            let path = op.extra.get("path").and_then(|v| v.as_str()).unwrap_or("");
            let name = op.extra.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let items: Vec<String> = op
                .extra
                .get("items")
                .and_then(|v| v.as_array())
                .map(|arr| {
                    arr.iter()
                        .filter_map(|x| x.as_str().map(|s| s.to_string()))
                        .collect()
                })
                .unwrap_or_default();

            match registry::read_reg_snapshot(path, name, None) {
                Ok(snap) => {
                    let cur = snap
                        .data
                        .as_ref()
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .to_string();
                    let mut parts: Vec<String> = cur
                        .split(';')
                        .map(|s| s.trim().to_string())
                        .filter(|s| !s.is_empty())
                        .collect();
                    for item in &items {
                        if !parts.iter().any(|p| p.eq_ignore_ascii_case(item)) {
                            parts.push(item.clone());
                        }
                    }
                    let new_val = parts.join(";");
                    match registry::write_reg_value(path, name, "String", &json!(new_val)) {
                        Ok(()) => OperationRecord {
                            operation_id: op.operation_id.clone(),
                            op_type: op.op_type.clone(),
                            target: format!("{}\\{}", path, name),
                            ok: true,
                            skipped: false,
                            message: format!("已追加并写入 {} = {}", name, new_val),
                            before: serde_json::to_value(snap).ok(),
                            after: Some(json!({ "data": new_val })),
                        },
                        Err(e) => OperationRecord {
                            operation_id: op.operation_id.clone(),
                            op_type: op.op_type.clone(),
                            target: format!("{}\\{}", path, name),
                            ok: false,
                            skipped: false,
                            message: e.to_string(),
                            before: serde_json::to_value(snap).ok(),
                            after: None,
                        },
                    }
                }
                Err(e) => OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: format!("{}\\{}", path, name),
                    ok: false,
                    skipped: false,
                    message: e.to_string(),
                    before: None,
                    after: None,
                },
            }
        }
        "powerplan" => {
            let target = op.extra.get("target").and_then(|v| v.as_str()).unwrap_or("");
            let name = op.extra.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let file = op.extra.get("file").and_then(|v| v.as_str());

            let (_, active_out, _) = run_hidden("powercfg", &["/getactivescheme"])
                .unwrap_or((0, String::new(), String::new()));
            let prev_guid = active_out
                .split_whitespace()
                .find(|s| s.len() == 36 && s.contains('-'))
                .unwrap_or("")
                .to_string();

            let mut created = false;
            if let Some(pow_file) = file {
                let pow_path = config_dir.join("powerplans").join(pow_file);
                if let Some(p_str) = pow_path.to_str() {
                    let (c, _, err) = run_hidden("powercfg", &["/import", p_str, target])
                        .unwrap_or((-1, String::new(), "import 失败".to_string()));
                    if c == 0 {
                        created = true;
                        let _ = run_hidden("powercfg", &["/changename", target, name]);
                    } else if !err.is_empty() {
                        return OperationRecord {
                            operation_id: op.operation_id.clone(),
                            op_type: op.op_type.clone(),
                            target: target.to_string(),
                            ok: false,
                            skipped: false,
                            message: format!("导入电源计划失败: {}", err.trim()),
                            before: None,
                            after: None,
                        };
                    }
                }
            }

            let (code, _, err) = run_hidden("powercfg", &["/setactive", target])
                .unwrap_or((-1, String::new(), "切换失败".to_string()));
            OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: name.to_string(),
                ok: code == 0,
                skipped: false,
                message: if code == 0 {
                    format!("已切换电源计划为「{}」", name)
                } else {
                    format!("切换电源计划失败: {}", err.trim())
                },
                before: Some(json!({ "prevGuid": prev_guid, "createdGuid": if created { Some(target) } else { None } })),
                after: Some(json!({ "activeGuid": target })),
            }
        }
        "restartExplorer" => match restart_explorer() {
            Ok(msg) => OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: "explorer.exe".to_string(),
                ok: true,
                skipped: true,
                message: msg,
                before: None,
                after: None,
            },
            Err(e) => OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: "explorer.exe".to_string(),
                ok: false,
                skipped: false,
                message: e.to_string(),
                before: None,
                after: None,
            },
        },
        "restorePoint" => match create_restore_point("BaiTweak 手动还原点") {
            Ok(msg) => OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: "SystemRestore".to_string(),
                ok: true,
                skipped: true,
                message: msg,
                before: None,
                after: None,
            },
            Err(e) => OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: "SystemRestore".to_string(),
                ok: false,
                skipped: false,
                message: e.to_string(),
                before: None,
                after: None,
            },
        },
        "fsutil" => {
            let name = op.extra.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let data = op.extra.get("data").and_then(|v| v.as_i64()).unwrap_or(0);
            let data_str = data.to_string();
            let (_, before_out, _) = run_hidden("fsutil", &["behavior", "query", name])
                .unwrap_or((0, String::new(), String::new()));
            let (code, _, err) = run_hidden("fsutil", &["behavior", "set", name, &data_str])
                .unwrap_or((-1, String::new(), "fsutil 执行失败".to_string()));
            OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: format!("fsutil {}", name),
                ok: code == 0,
                skipped: false,
                message: if code == 0 {
                    format!("fsutil {} 已设为 {}", name, data)
                } else {
                    format!("fsutil 设置失败: {}", err.trim())
                },
                before: Some(json!({ "name": name, "raw": before_out.trim() })),
                after: Some(json!({ "data": data })),
            }
        }
        "powercfg" => {
            let subgroup = op.extra.get("subgroup").and_then(|v| v.as_str()).unwrap_or("");
            let setting = op.extra.get("setting").and_then(|v| v.as_str()).unwrap_or("");
            let data = op.extra.get("data").and_then(|v| v.as_i64()).unwrap_or(0);
            let rb = op.extra.get("rollbackData").and_then(|v| v.as_i64()).unwrap_or(1);
            let val = data.to_string();
            let (c1, _, err1) = run_hidden("powercfg", &["/setacvalueindex", "SCHEME_CURRENT", subgroup, setting, &val])
                .unwrap_or((-1, String::new(), "powercfg AC 失败".to_string()));
            let (c2, _, _) = run_hidden("powercfg", &["/setdcvalueindex", "SCHEME_CURRENT", subgroup, setting, &val])
                .unwrap_or((-1, String::new(), String::new()));
            let _ = run_hidden("powercfg", &["/setactive", "SCHEME_CURRENT"]);
            let ok = c1 == 0 && c2 == 0;
            OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: format!("powercfg {}", setting),
                ok,
                skipped: false,
                message: if ok {
                    format!("电源设置已写入 AC/DC = {}", data)
                } else {
                    format!("电源设置写入失败: {}", err1.trim())
                },
                before: Some(json!({ "subgroup": subgroup, "setting": setting, "rollbackData": rb })),
                after: Some(json!({ "data": data })),
            }
        }
        "registryEach" => {
            let root = op.extra.get("root").and_then(|v| v.as_str()).unwrap_or("");
            let values = op.extra.get("values").and_then(|v| v.as_array()).cloned().unwrap_or_default();
            let mut snaps = Vec::new();
            let mut ok_count = 0usize;
            if let Ok((hive, sub)) = registry::parse_hive_and_subkey(root) {
                if let Ok(parent) = hive.open_subkey_with_flags(&sub, winreg::enums::KEY_READ) {
                    for child in parent.enum_keys().flatten() {
                        let child_path = format!("{}\\{}", root, child);
                        for v in &values {
                            if let (Some(vname), Some(vkind), Some(vdata)) = (
                                v.get("name").and_then(|x| x.as_str()),
                                v.get("kind").and_then(|x| x.as_str()),
                                v.get("data"),
                            ) {
                                if let Ok(snap) = registry::read_reg_snapshot(&child_path, vname, None) {
                                    if registry::write_reg_value(&child_path, vname, vkind, vdata).is_ok() {
                                        snaps.push(snap);
                                        ok_count += 1;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: root.to_string(),
                ok: ok_count > 0,
                skipped: ok_count == 0,
                message: format!("已对子键批量写入 {} 项注册表值", ok_count),
                before: serde_json::to_value(snaps).ok(),
                after: Some(json!({ "count": ok_count })),
            }
        }
        _ => OperationRecord {
            operation_id: op.operation_id.clone(),
            op_type: op.op_type.clone(),
            target: op.operation_id.clone(),
            ok: true,
            skipped: true,
            message: format!("操作类型 {} 请在对应专用工具页执行", op.op_type),
            before: None,
            after: None,
        },
    }
}

pub fn apply_module(
    module: &CatalogModule,
    config_dir: &Path,
    overrides: &HashMap<String, Value>,
) -> Result<JournalEntry> {
    let mut records = Vec::new();
    let mut any_failed = false;
    let mut any_changed = false;

    for op in &module.ops {
        let rec = apply_single_op(op, config_dir, overrides);
        if !rec.ok {
            any_failed = true;
        } else if !rec.skipped {
            any_changed = true;
        }
        records.push(rec);
    }

    let status = if any_failed && any_changed {
        "partial"
    } else if any_failed {
        "failed"
    } else if any_changed {
        "applied"
    } else {
        "reverted"
    };

    let entry = journal::new_entry(&module.id, &module.name, "apply", status, None, records);
    let mut doc = journal::load_journal()?;
    doc.entries.insert(0, entry.clone());
    journal::save_journal(&mut doc)?;
    Ok(entry)
}

pub fn rollback_entry(entry_id: &str) -> Result<JournalEntry> {
    let mut doc = journal::load_journal()?;
    let target = doc
        .entries
        .iter()
        .find(|e| e.id == entry_id)
        .cloned()
        .ok_or_else(|| anyhow!("账本中未找到事务 {}", entry_id))?;

    let mut undo_records = Vec::new();
    let mut any_failed = false;

    for op in target.operations.iter().rev() {
        if op.skipped || !op.ok {
            continue;
        }
        let rec = match op.op_type.as_str() {
            "registry" | "registryAppend" => {
                if let Some(before) = &op.before {
                    match serde_json::from_value::<registry::RegSnapshot>(before.clone()) {
                        Ok(snap) => match registry::restore_reg_snapshot(&snap) {
                            Ok(msg) => OperationRecord {
                                operation_id: op.operation_id.clone(),
                                op_type: op.op_type.clone(),
                                target: op.target.clone(),
                                ok: true,
                                skipped: false,
                                message: msg,
                                before: op.after.clone(),
                                after: op.before.clone(),
                            },
                            Err(e) => {
                                any_failed = true;
                                OperationRecord {
                                    operation_id: op.operation_id.clone(),
                                    op_type: op.op_type.clone(),
                                    target: op.target.clone(),
                                    ok: false,
                                    skipped: false,
                                    message: e.to_string(),
                                    before: None,
                                    after: None,
                                }
                            }
                        },
                        Err(e) => {
                            any_failed = true;
                            OperationRecord {
                                operation_id: op.operation_id.clone(),
                                op_type: op.op_type.clone(),
                                target: op.target.clone(),
                                ok: false,
                                skipped: false,
                                message: format!("快照格式无效: {}", e),
                                before: None,
                                after: None,
                            }
                        }
                    }
                } else {
                    OperationRecord {
                        operation_id: op.operation_id.clone(),
                        op_type: op.op_type.clone(),
                        target: op.target.clone(),
                        ok: true,
                        skipped: true,
                        message: "无快照，无需还原".to_string(),
                        before: None,
                        after: None,
                    }
                }
            }
            "service" => {
                let mut ok = false;
                let mut msg = "未恢复服务".to_string();
                if let Some(before) = &op.before {
                    if let Ok(snap) = serde_json::from_value::<registry::RegSnapshot>(before.clone())
                    {
                        let start_val = snap.data.and_then(|v| v.as_u64()).unwrap_or(3);
                        let sc_mode = match start_val {
                            2 => "auto",
                            3 => "demand",
                            4 => "disabled",
                            _ => "demand",
                        };
                        let arg = format!("start={}", sc_mode);
                        if let Ok((0, _, _)) = run_hidden("sc.exe", &["config", &op.target, &arg]) {
                            ok = true;
                            msg = format!("服务 {} 已恢复为 {}", op.target, sc_mode);
                        }
                    }
                }
                if !ok {
                    any_failed = true;
                }
                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: op.target.clone(),
                    ok,
                    skipped: false,
                    message: msg,
                    before: None,
                    after: None,
                }
            }
            "powerplan" => {
                let mut ok = true;
                let mut msg = String::new();
                if let Some(before) = &op.before {
                    if let Some(prev) = before.get("prevGuid").and_then(|v| v.as_str()) {
                        if !prev.is_empty() {
                            let _ = run_hidden("powercfg", &["/setactive", prev]);
                            msg.push_str(&format!("已切回原电源计划 {}", prev));
                        }
                    }
                    if let Some(created) = before.get("createdGuid").and_then(|v| v.as_str()) {
                        let _ = run_hidden("powercfg", &["/delete", created]);
                        msg.push_str(&format!("；已删除导入计划 {}", created));
                    }
                } else {
                    ok = false;
                    msg = "缺少原电源计划快照".to_string();
                }
                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: op.target.clone(),
                    ok,
                    skipped: false,
                    message: msg,
                    before: None,
                    after: None,
                }
            }
            "task" => {
                let mut restored = 0usize;
                let mut failed = 0usize;
                if let Some(before) = &op.before {
                    let mut list = Vec::new();
                    if let Some(arr) = before.get("tasks").and_then(|v| v.as_array()) {
                        for item in arr {
                            if let Some(s) = item.as_str() {
                                list.push(s.to_string());
                            }
                        }
                    } else if let Some(one) = before.get("task").and_then(|v| v.as_str()) {
                        list.push(one.to_string());
                    }
                    for task_name in list {
                        if let Ok((0, _, _)) =
                            run_hidden("schtasks.exe", &["/Change", "/TN", &task_name, "/ENABLE"])
                        {
                            restored += 1;
                        } else {
                            failed += 1;
                        }
                    }
                }
                let ok = failed == 0;
                if !ok {
                    any_failed = true;
                }
                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: op.target.clone(),
                    ok,
                    skipped: restored == 0 && failed == 0,
                    message: if failed > 0 {
                        format!("已恢复 {} 个任务，{} 个恢复失败", restored, failed)
                    } else {
                        format!("已重新启用 {} 个计划任务", restored)
                    },
                    before: None,
                    after: None,
                }
            }
            "powercfg" => {
                let mut ok = false;
                let mut msg = "未恢复电源设置".to_string();
                if let Some(before) = &op.before {
                    if let (Some(sg), Some(st), Some(rb)) = (
                        before.get("subgroup").and_then(|v| v.as_str()),
                        before.get("setting").and_then(|v| v.as_str()),
                        before.get("rollbackData").and_then(|v| v.as_i64()),
                    ) {
                        let v = rb.to_string();
                        let c1 = run_hidden("powercfg", &["/setacvalueindex", "SCHEME_CURRENT", sg, st, &v]);
                        let c2 = run_hidden("powercfg", &["/setdcvalueindex", "SCHEME_CURRENT", sg, st, &v]);
                        let _ = run_hidden("powercfg", &["/setactive", "SCHEME_CURRENT"]);
                        if matches!(c1, Ok((0, _, _))) && matches!(c2, Ok((0, _, _))) {
                            ok = true;
                            msg = format!("已恢复电源设置 AC/DC = {}", rb);
                        }
                    }
                }
                if !ok { any_failed = true; }
                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: op.target.clone(),
                    ok,
                    skipped: false,
                    message: msg,
                    before: None,
                    after: None,
                }
            }
            "registryEach" => {
                let mut restored = 0usize;
                if let Some(before) = &op.before {
                    if let Ok(snaps) = serde_json::from_value::<Vec<registry::RegSnapshot>>(before.clone()) {
                        for s in snaps {
                            if registry::restore_reg_snapshot(&s).is_ok() {
                                restored += 1;
                            }
                        }
                    }
                }
                OperationRecord {
                    operation_id: op.operation_id.clone(),
                    op_type: op.op_type.clone(),
                    target: op.target.clone(),
                    ok: true,
                    skipped: false,
                    message: format!("已批量还原 {} 项子键注册表值", restored),
                    before: None,
                    after: None,
                }
            }
            _ => OperationRecord {
                operation_id: op.operation_id.clone(),
                op_type: op.op_type.clone(),
                target: op.target.clone(),
                ok: true,
                skipped: true,
                message: "无需额外回滚".to_string(),
                before: None,
                after: None,
            },
        };
        undo_records.push(rec);
    }

    if !any_failed {
        if let Some(orig) = doc.entries.iter_mut().find(|e| e.id == entry_id) {
            orig.status = "reverted".to_string();
        }
    }

    let rb_entry = journal::new_entry(
        &target.module_id,
        &target.module_name,
        "rollback",
        if any_failed { "failed" } else { "reverted" },
        Some(entry_id.to_string()),
        undo_records,
    );
    doc.entries.insert(0, rb_entry.clone());
    journal::save_journal(&mut doc)?;
    Ok(rb_entry)
}
