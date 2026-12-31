use anyhow::{Context, Result};
use chrono::Utc;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::fs;
use std::path::PathBuf;
use uuid::Uuid;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JournalDocument {
    pub schema_version: u32,
    pub updated_at: String,
    pub entries: Vec<JournalEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JournalEntry {
    pub id: String,
    pub module_id: String,
    pub module_name: String,
    pub action: String, // "apply" | "rollback"
    pub status: String, // "applied" | "reverted" | "failed" | "partial"
    pub timestamp: String,
    pub target_entry_id: Option<String>,
    pub operations: Vec<OperationRecord>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OperationRecord {
    pub operation_id: String,
    pub op_type: String,
    pub target: String,
    pub ok: bool,
    pub skipped: bool,
    pub message: String,
    pub before: Option<Value>,
    pub after: Option<Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportedProfile {
    pub name: String,
    pub exported_at: String,
    pub modules: Vec<String>,
}

pub fn resolve_state_dir() -> PathBuf {
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            if dir.join("portable.marker").exists() {
                return dir.join("state");
            }
        }
    }
    if let Ok(cwd) = std::env::current_dir() {
        if cwd.join("config").exists() {
            return cwd.join("state");
        }
    }
    if let Ok(appdata) = std::env::var("LOCALAPPDATA") {
        return PathBuf::from(appdata).join("BaiTweak").join("state");
    }
    PathBuf::from("state")
}

pub fn journal_path() -> PathBuf {
    resolve_state_dir().join("journal.json")
}

pub fn load_journal() -> Result<JournalDocument> {
    let path = journal_path();
    if !path.exists() {
        return Ok(JournalDocument {
            schema_version: 2,
            updated_at: Utc::now().to_rfc3339(),
            entries: Vec::new(),
        });
    }
    let raw = fs::read_to_string(&path).with_context(|| "读取事务账本失败")?;
    let doc: JournalDocument = serde_json::from_str(&raw).with_context(|| "解析事务账本失败")?;
    Ok(doc)
}

pub fn save_journal(doc: &mut JournalDocument) -> Result<()> {
    let path = journal_path();
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    doc.updated_at = Utc::now().to_rfc3339();
    let tmp = path.with_extension("json.tmp");
    let bak = path.with_extension("json.bak");
    let json = serde_json::to_string_pretty(doc)?;
    fs::write(&tmp, json)?;
    if path.exists() {
        let _ = fs::copy(&path, &bak);
    }
    fs::rename(&tmp, &path)?;
    Ok(())
}

pub fn new_entry(
    module_id: &str,
    module_name: &str,
    action: &str,
    status: &str,
    target_entry_id: Option<String>,
    operations: Vec<OperationRecord>,
) -> JournalEntry {
    JournalEntry {
        id: Uuid::new_v4().to_string(),
        module_id: module_id.to_string(),
        module_name: module_name.to_string(),
        action: action.to_string(),
        status: status.to_string(),
        timestamp: Utc::now().to_rfc3339(),
        target_entry_id,
        operations,
    }
}

pub fn active_applied_module_ids(doc: &JournalDocument) -> Vec<String> {
    let mut active = Vec::new();
    for entry in &doc.entries {
        if entry.action == "apply" && entry.status == "applied" {
            if !active.contains(&entry.module_id) {
                active.push(entry.module_id.clone());
            }
        }
    }
    active
}

pub fn prune_reverted(doc: &mut JournalDocument) -> usize {
    let before = doc.entries.len();
    doc.entries
        .retain(|e| e.action == "apply" && (e.status == "applied" || e.status == "partial"));
    before.saturating_sub(doc.entries.len())
}
