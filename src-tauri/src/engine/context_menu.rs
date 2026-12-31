use anyhow::Result;
use serde::{Deserialize, Serialize};
use winreg::enums::*;
use winreg::RegKey;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ContextMenuItem {
    pub id: String,
    pub scope: String, // "文件" | "文件夹" | "桌面/目录背景"
    pub reg_path: String,
    pub name: String,
    pub label: String,
    pub enabled: bool,
}

pub fn list_context_menu_items() -> Vec<ContextMenuItem> {
    let roots = [
        ("文件", r"*\shell"),
        ("文件夹", r"Directory\shell"),
        ("桌面/目录背景", r"Directory\Background\shell"),
    ];

    let hkcr = RegKey::predef(HKEY_CLASSES_ROOT);
    let mut items = Vec::new();

    for (scope, sub) in roots {
        let Ok(parent) = hkcr.open_subkey_with_flags(sub, KEY_READ) else {
            continue;
        };
        for name in parent.enum_keys().flatten() {
            let full = format!("{}\\{}", sub, name);
            let Ok(key) = hkcr.open_subkey_with_flags(&full, KEY_READ) else {
                continue;
            };
            let label = key
                .get_value::<String, _>("MUIVerb")
                .or_else(|_| key.get_value::<String, _>(""))
                .unwrap_or_else(|_| name.clone());
            let disabled = key.get_raw_value("LegacyDisable").is_ok();

            items.push(ContextMenuItem {
                id: format!("{}:{}", scope, name),
                scope: scope.to_string(),
                reg_path: full,
                name,
                label,
                enabled: !disabled,
            });
        }
    }
    items
}

pub fn toggle_context_menu_item(reg_path: &str, enable: bool) -> Result<String> {
    let hkcr = RegKey::predef(HKEY_CLASSES_ROOT);
    let key = hkcr.open_subkey_with_flags(reg_path, KEY_READ | KEY_SET_VALUE)?;
    if enable {
        let _ = key.delete_value("LegacyDisable");
        Ok(format!("已恢复右键菜单项 ({})", reg_path))
    } else {
        key.set_value("LegacyDisable", &"")?;
        Ok(format!("已禁用右键菜单项 ({}，随时可无损恢复)", reg_path))
    }
}
