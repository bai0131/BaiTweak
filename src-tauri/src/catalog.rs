use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogDocument {
    pub schema_version: u32,
    pub catalog_version: String,
    pub categories: Vec<CatalogCategory>,
    #[serde(default)]
    pub settings_groups: Vec<SettingsGroup>,
    pub modules: Vec<CatalogModule>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogCategory {
    pub id: String,
    pub name: String,
    pub desc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsGroup {
    pub id: String,
    pub name: String,
    pub modules: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogModule {
    pub id: String,
    pub name: String,
    pub category: String,
    pub risk: String,
    #[serde(default = "default_nature")]
    pub nature: String,
    pub desc: String,
    #[serde(default)]
    pub need_confirm: bool,
    #[serde(default)]
    pub locked: bool,
    #[serde(default)]
    pub read_only: bool,
    #[serde(default)]
    pub needs_explorer_restart: bool,
    #[serde(default)]
    pub conditions: Option<Value>,
    pub ops: Vec<CatalogOperation>,
}

fn default_nature() -> String {
    "optimize".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogOperation {
    #[serde(rename = "type")]
    pub op_type: String,
    pub operation_id: String,
    #[serde(flatten)]
    pub extra: HashMap<String, Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProfilesDocument {
    pub schema_version: u32,
    pub catalog_version: String,
    pub profiles: Vec<CatalogProfile>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogProfile {
    pub id: String,
    pub name: String,
    pub desc: String,
    pub modules: Vec<String>,
}

pub fn resolve_config_dir() -> Result<PathBuf> {
    let mut candidates = Vec::new();
    if let Ok(exe) = std::env::current_exe() {
        for anc in exe.ancestors().skip(1) {
            candidates.push(anc.join("config"));
            candidates.push(anc.join("resources").join("config"));
        }
    }
    if let Ok(cwd) = std::env::current_dir() {
        for anc in cwd.ancestors() {
            candidates.push(anc.join("config"));
        }
    }

    for path in &candidates {
        if path.join("modules.json").exists() {
            return Ok(path.clone());
        }
    }
    anyhow::bail!("未找到 config/modules.json，已检查路径: {:?}", candidates)
}

pub fn load_catalog(config_dir: &Path) -> Result<CatalogDocument> {
    let raw = fs::read_to_string(config_dir.join("modules.json"))
        .with_context(|| "读取 modules.json 失败")?;
    let clean = raw.trim_start_matches('\u{feff}');
    let doc: CatalogDocument =
        serde_json::from_str(clean).with_context(|| "解析 modules.json 失败")?;
    Ok(doc)
}

pub fn load_profiles(config_dir: &Path) -> Result<ProfilesDocument> {
    let raw = fs::read_to_string(config_dir.join("profiles.json"))
        .with_context(|| "读取 profiles.json 失败")?;
    let clean = raw.trim_start_matches('\u{feff}');
    let doc: ProfilesDocument =
        serde_json::from_str(clean).with_context(|| "解析 profiles.json 失败")?;
    Ok(doc)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn catalog_and_profiles_parse_cleanly() {
        let dir = Path::new(env!("CARGO_MANIFEST_DIR")).parent().unwrap().join("config");
        let cat = load_catalog(&dir).expect("modules.json 解析失败");
        let prof = load_profiles(&dir).expect("profiles.json 解析失败");
        assert_eq!(cat.modules.len(), 118);
        assert_eq!(prof.profiles.len(), 9);
    }
}

