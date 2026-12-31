mod catalog;
mod engine;
mod journal;

use catalog::{CatalogDocument, ProfilesDocument};
use engine::apps::{InstalledSoftware, StartupItem, UwpAppItem, WingetPackage};
use engine::cleaner::{CleanCategory, CleanResult};
use engine::context_menu::ContextMenuItem;
use engine::disk::DiskAnalysisResult;
use engine::extras::{FileLockProcess, HardwareDetails, UpdateCheckResult, WifiCredential};
use engine::network::{DnsBenchmarkItem, NetworkAdapterInfo};
use engine::system::{ModuleRuntimeStatus, SystemOverview};
use journal::{ExportedProfile, JournalDocument, JournalEntry};
use serde_json::Value;
use std::collections::HashMap;

#[tauri::command]
fn get_system_overview() -> SystemOverview {
    engine::system::get_system_overview()
}

#[tauri::command]
fn get_catalog() -> Result<CatalogDocument, String> {
    let dir = catalog::resolve_config_dir().map_err(|e| e.to_string())?;
    catalog::load_catalog(&dir).map_err(|e| e.to_string())
}

#[tauri::command]
fn get_profiles() -> Result<ProfilesDocument, String> {
    let dir = catalog::resolve_config_dir().map_err(|e| e.to_string())?;
    catalog::load_profiles(&dir).map_err(|e| e.to_string())
}

#[tauri::command]
fn get_modules_status() -> Result<Vec<ModuleRuntimeStatus>, String> {
    let dir = catalog::resolve_config_dir().map_err(|e| e.to_string())?;
    let cat = catalog::load_catalog(&dir).map_err(|e| e.to_string())?;
    let j = journal::load_journal().map_err(|e| e.to_string())?;
    let active_ids = journal::active_applied_module_ids(&j);

    Ok(cat
        .modules
        .iter()
        .map(|m| {
            let is_active = active_ids.contains(&m.id);
            engine::system::evaluate_module_status(m, is_active)
        })
        .collect())
}

#[tauri::command]
fn apply_module(
    module_id: String,
    overrides: Option<HashMap<String, Value>>,
) -> Result<JournalEntry, String> {
    let dir = catalog::resolve_config_dir().map_err(|e| e.to_string())?;
    let cat = catalog::load_catalog(&dir).map_err(|e| e.to_string())?;
    let module = cat
        .modules
        .iter()
        .find(|m| m.id == module_id)
        .ok_or_else(|| format!("未找到模块 {}", module_id))?;
    let ov = overrides.unwrap_or_default();
    engine::system::apply_module(module, &dir, &ov).map_err(|e| e.to_string())
}

#[tauri::command]
fn apply_modules_batch(module_ids: Vec<String>) -> Result<Vec<JournalEntry>, String> {
    let dir = catalog::resolve_config_dir().map_err(|e| e.to_string())?;
    let cat = catalog::load_catalog(&dir).map_err(|e| e.to_string())?;
    let ov = HashMap::new();
    let mut results = Vec::new();
    for id in module_ids {
        if let Some(m) = cat.modules.iter().find(|x| x.id == id) {
            if let Ok(entry) = engine::system::apply_module(m, &dir, &ov) {
                results.push(entry);
            }
        }
    }
    Ok(results)
}

#[tauri::command]
fn rollback_profile(module_ids: Vec<String>) -> Result<Vec<JournalEntry>, String> {
    let doc = journal::load_journal().map_err(|e| e.to_string())?;
    let entry_ids: Vec<String> = doc
        .entries
        .iter()
        .filter(|e| {
            e.action == "apply" && e.status == "applied" && module_ids.contains(&e.module_id)
        })
        .map(|e| e.id.clone())
        .collect();
    let mut results = Vec::new();
    for eid in entry_ids {
        if let Ok(res) = engine::system::rollback_entry(&eid) {
            results.push(res);
        }
    }
    Ok(results)
}

#[tauri::command]
fn import_profile_json(json_str: String) -> Result<Vec<JournalEntry>, String> {
    let profile: ExportedProfile =
        serde_json::from_str(&json_str).map_err(|e| format!("配置 JSON 格式错误: {}", e))?;
    apply_modules_batch(profile.modules)
}

#[tauri::command]
fn get_journal() -> Result<JournalDocument, String> {
    journal::load_journal().map_err(|e| e.to_string())
}

#[tauri::command]
fn rollback_transaction(entry_id: String) -> Result<JournalEntry, String> {
    engine::system::rollback_entry(&entry_id).map_err(|e| e.to_string())
}

#[tauri::command]
fn prune_journal() -> Result<usize, String> {
    let mut doc = journal::load_journal().map_err(|e| e.to_string())?;
    let removed = journal::prune_reverted(&mut doc);
    journal::save_journal(&mut doc).map_err(|e| e.to_string())?;
    Ok(removed)
}

#[tauri::command]
fn export_active_profile(name: String) -> Result<String, String> {
    let doc = journal::load_journal().map_err(|e| e.to_string())?;
    let profile = ExportedProfile {
        name,
        exported_at: chrono::Utc::now().to_rfc3339(),
        modules: journal::active_applied_module_ids(&doc),
    };
    serde_json::to_string_pretty(&profile).map_err(|e| e.to_string())
}

#[tauri::command]
fn restart_explorer() -> Result<String, String> {
    engine::system::restart_explorer().map_err(|e| e.to_string())
}

#[tauri::command]
fn create_restore_point(desc: String) -> Result<String, String> {
    engine::system::create_restore_point(&desc).map_err(|e| e.to_string())
}

#[tauri::command]
fn scan_junk() -> Vec<CleanCategory> {
    engine::cleaner::scan_junk()
}

#[tauri::command]
fn execute_clean(ids: Vec<String>) -> CleanResult {
    engine::cleaner::execute_clean(&ids)
}

#[tauri::command]
fn run_maintenance(action: String) -> Result<String, String> {
    engine::cleaner::run_maintenance_action(&action).map_err(|e| e.to_string())
}

#[tauri::command]
async fn benchmark_dns() -> Vec<DnsBenchmarkItem> {
    engine::network::benchmark_dns_providers().await
}

#[tauri::command]
fn list_adapters() -> Result<Vec<NetworkAdapterInfo>, String> {
    engine::network::list_network_adapters().map_err(|e| e.to_string())
}

#[tauri::command]
fn set_dns(adapter: String, primary: String, secondary: Option<String>) -> Result<String, String> {
    engine::network::set_adapter_dns(&adapter, &primary, secondary.as_deref())
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn read_hosts() -> Result<String, String> {
    engine::network::read_hosts_file().map_err(|e| e.to_string())
}

#[tauri::command]
fn save_hosts(content: String) -> Result<String, String> {
    engine::network::save_hosts_file(&content).map_err(|e| e.to_string())
}

#[tauri::command]
fn list_startup() -> Vec<StartupItem> {
    engine::apps::list_startup_items()
}

#[tauri::command]
fn toggle_startup(scope: String, name: String, enable: bool) -> Result<String, String> {
    engine::apps::toggle_startup_item(&scope, &name, enable).map_err(|e| e.to_string())
}

#[tauri::command]
fn list_winget_packages() -> Vec<WingetPackage> {
    engine::apps::curated_winget_packages()
}

#[tauri::command]
fn install_winget_package(package_id: String) -> Result<String, String> {
    engine::apps::winget_install(&package_id).map_err(|e| e.to_string())
}

#[tauri::command]
fn upgrade_all_winget() -> Result<String, String> {
    engine::apps::winget_upgrade_all().map_err(|e| e.to_string())
}

#[tauri::command]
fn list_installed_software() -> Vec<InstalledSoftware> {
    engine::apps::list_installed_software()
}

#[tauri::command]
fn uninstall_software(uninstall_string: String) -> Result<String, String> {
    engine::apps::run_uninstall_command(&uninstall_string).map_err(|e| e.to_string())
}

#[tauri::command]
fn list_uwp_apps() -> Result<Vec<UwpAppItem>, String> {
    engine::apps::list_removable_uwp_apps().map_err(|e| e.to_string())
}

#[tauri::command]
fn remove_uwp_app(package_full_name: String) -> Result<String, String> {
    engine::apps::remove_uwp_app(&package_full_name).map_err(|e| e.to_string())
}

#[tauri::command]
fn analyze_disk(root: String, min_file_mb: Option<u64>) -> DiskAnalysisResult {
    engine::disk::analyze_directory(&root, min_file_mb)
}

#[tauri::command]
fn list_context_menu() -> Vec<ContextMenuItem> {
    engine::context_menu::list_context_menu_items()
}

#[tauri::command]
fn toggle_context_menu(reg_path: String, enable: bool) -> Result<String, String> {
    engine::context_menu::toggle_context_menu_item(&reg_path, enable).map_err(|e| e.to_string())
}

#[tauri::command]
fn list_wifi_passwords() -> Result<Vec<WifiCredential>, String> {
    engine::extras::list_wifi_passwords().map_err(|e| e.to_string())
}

#[tauri::command]
fn get_hardware_details() -> Result<HardwareDetails, String> {
    engine::extras::get_hardware_details().map_err(|e| e.to_string())
}

#[tauri::command]
fn find_file_locks(target_path: String) -> Result<Vec<FileLockProcess>, String> {
    engine::extras::find_file_locks(&target_path).map_err(|e| e.to_string())
}

#[tauri::command]
fn kill_process(pid: u32) -> Result<String, String> {
    engine::extras::kill_process_by_pid(pid).map_err(|e| e.to_string())
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct AppPathsInfo {
    config_dir: String,
    state_dir: String,
    journal_file: String,
    is_portable: bool,
}

#[tauri::command]
fn get_app_paths() -> AppPathsInfo {
    let config_dir = catalog::resolve_config_dir()
        .map(|p| p.to_string_lossy().to_string())
        .unwrap_or_default();
    let state_dir = journal::resolve_state_dir();
    let journal_file = journal::journal_path();
    let is_portable = std::env::current_exe()
        .ok()
        .and_then(|e| e.parent().map(|d| d.join("portable.marker").exists()))
        .unwrap_or(false);
    AppPathsInfo {
        config_dir,
        state_dir: state_dir.to_string_lossy().to_string(),
        journal_file: journal_file.to_string_lossy().to_string(),
        is_portable,
    }
}

#[tauri::command]
fn open_folder(path: String) -> Result<String, String> {
    let _ = std::fs::create_dir_all(&path);
    std::process::Command::new("explorer.exe")
        .arg(&path)
        .spawn()
        .map_err(|e| format!("无法打开目录: {}", e))?;
    Ok(format!("已打开目录 {}", path))
}

#[tauri::command]
fn check_update(repo: String) -> Result<UpdateCheckResult, String> {
    engine::extras::check_github_update(&repo).map_err(|e| e.to_string())
}

#[tauri::command]
fn open_url(url: String) -> Result<String, String> {
    engine::extras::open_external_url(&url).map_err(|e| e.to_string())
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![
            get_system_overview,
            get_catalog,
            get_profiles,
            get_modules_status,
            apply_module,
            apply_modules_batch,
            rollback_profile,
            import_profile_json,
            get_journal,
            rollback_transaction,
            prune_journal,
            export_active_profile,
            restart_explorer,
            create_restore_point,
            scan_junk,
            execute_clean,
            run_maintenance,
            benchmark_dns,
            list_adapters,
            set_dns,
            read_hosts,
            save_hosts,
            list_startup,
            toggle_startup,
            list_winget_packages,
            install_winget_package,
            upgrade_all_winget,
            list_installed_software,
            uninstall_software,
            list_uwp_apps,
            remove_uwp_app,
            analyze_disk,
            list_context_menu,
            toggle_context_menu,
            list_wifi_passwords,
            get_hardware_details,
            find_file_locks,
            kill_process,
            get_app_paths,
            open_folder,
            check_update,
            open_url,
        ])
        .run(tauri::generate_context!())
        .expect("error while running BaiTweak");
}
