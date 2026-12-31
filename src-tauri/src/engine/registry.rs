use anyhow::{anyhow, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use winreg::enums::*;
use winreg::{RegKey, RegValue};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RegSnapshot {
    pub path: String,
    pub name: String,
    pub key_existed: bool,
    pub value_existed: bool,
    pub kind: Option<String>,
    pub data: Option<Value>,
    pub rollback_remove_key: Option<String>,
    pub rollback_key_existed: Option<bool>,
}

pub fn parse_hive_and_subkey(ps_path: &str) -> Result<(RegKey, String)> {
    let trimmed = ps_path.trim();
    if let Some(rest) = trimmed
        .strip_prefix("HKLM:\\")
        .or_else(|| trimmed.strip_prefix("HKLM\\"))
        .or_else(|| trimmed.strip_prefix("HKEY_LOCAL_MACHINE\\"))
    {
        return Ok((RegKey::predef(HKEY_LOCAL_MACHINE), rest.to_string()));
    }
    if let Some(rest) = trimmed
        .strip_prefix("HKCU:\\")
        .or_else(|| trimmed.strip_prefix("HKCU\\"))
        .or_else(|| trimmed.strip_prefix("HKEY_CURRENT_USER\\"))
    {
        return Ok((RegKey::predef(HKEY_CURRENT_USER), rest.to_string()));
    }
    if let Some(rest) = trimmed
        .strip_prefix("HKCR:\\")
        .or_else(|| trimmed.strip_prefix("HKCR\\"))
    {
        return Ok((RegKey::predef(HKEY_CLASSES_ROOT), rest.to_string()));
    }
    Err(anyhow!("不支持的注册表路径前缀: {}", ps_path))
}

fn normalize_value_name(name: &str) -> &str {
    if name.eq_ignore_ascii_case("(default)") {
        ""
    } else {
        name
    }
}

fn reg_value_to_json(val: &RegValue) -> (String, Value) {
    match val.vtype {
        REG_DWORD => {
            let n = if val.bytes.len() >= 4 {
                u32::from_le_bytes([val.bytes[0], val.bytes[1], val.bytes[2], val.bytes[3]])
            } else {
                0
            };
            ("DWord".to_string(), json!(n))
        }
        REG_QWORD => {
            let n = if val.bytes.len() >= 8 {
                u64::from_le_bytes([
                    val.bytes[0],
                    val.bytes[1],
                    val.bytes[2],
                    val.bytes[3],
                    val.bytes[4],
                    val.bytes[5],
                    val.bytes[6],
                    val.bytes[7],
                ])
            } else {
                0
            };
            ("QWord".to_string(), json!(n))
        }
        REG_SZ | REG_EXPAND_SZ => {
            let u16s: Vec<u16> = val
                .bytes
                .chunks_exact(2)
                .map(|c| u16::from_le_bytes([c[0], c[1]]))
                .collect();
            let s = String::from_utf16_lossy(&u16s)
                .trim_end_matches('\0')
                .to_string();
            let kind = if val.vtype == REG_EXPAND_SZ {
                "ExpandString"
            } else {
                "String"
            };
            (kind.to_string(), json!(s))
        }
        _ => ("Binary".to_string(), json!(val.bytes)),
    }
}

pub fn read_reg_snapshot(
    path: &str,
    name: &str,
    rollback_remove_key: Option<&str>,
) -> Result<RegSnapshot> {
    let (hive, subkey) = parse_hive_and_subkey(path)?;
    let actual_name = normalize_value_name(name);

    let rollback_key_existed = if let Some(rk) = rollback_remove_key {
        let (rh, rsub) = parse_hive_and_subkey(rk)?;
        Some(rh.open_subkey_with_flags(&rsub, KEY_READ).is_ok())
    } else {
        None
    };

    match hive.open_subkey_with_flags(&subkey, KEY_READ) {
        Ok(key) => match key.get_raw_value(actual_name) {
            Ok(raw) => {
                let (kind, data) = reg_value_to_json(&raw);
                Ok(RegSnapshot {
                    path: path.to_string(),
                    name: name.to_string(),
                    key_existed: true,
                    value_existed: true,
                    kind: Some(kind),
                    data: Some(data),
                    rollback_remove_key: rollback_remove_key.map(|s| s.to_string()),
                    rollback_key_existed,
                })
            }
            Err(_) => Ok(RegSnapshot {
                path: path.to_string(),
                name: name.to_string(),
                key_existed: true,
                value_existed: false,
                kind: None,
                data: None,
                rollback_remove_key: rollback_remove_key.map(|s| s.to_string()),
                rollback_key_existed,
            }),
        },
        Err(_) => Ok(RegSnapshot {
            path: path.to_string(),
            name: name.to_string(),
            key_existed: false,
            value_existed: false,
            kind: None,
            data: None,
            rollback_remove_key: rollback_remove_key.map(|s| s.to_string()),
            rollback_key_existed,
        }),
    }
}

pub fn write_reg_value(path: &str, name: &str, kind: &str, data: &Value) -> Result<()> {
    let (hive, subkey) = parse_hive_and_subkey(path)?;
    let actual_name = normalize_value_name(name);

    // 关键安全实践：已存在的键用 open_subkey_with_flags 打开，不重建清空子键
    let key = match hive.open_subkey_with_flags(&subkey, KEY_SET_VALUE | KEY_READ) {
        Ok(k) => k,
        Err(_) => {
            let (k, _) = hive.create_subkey(&subkey)?;
            k
        }
    };

    match kind {
        "DWord" => {
            let v: u32 = if let Some(n) = data.as_i64() {
                n as u32
            } else if let Some(n) = data.as_u64() {
                n as u32
            } else if let Some(s) = data.as_str() {
                s.parse::<i64>()? as u32
            } else {
                return Err(anyhow!("无效的 DWord 值: {:?}", data));
            };
            key.set_value(actual_name, &v)?;
        }
        "QWord" => {
            let v: u64 = if let Some(n) = data.as_u64() {
                n
            } else if let Some(n) = data.as_i64() {
                n as u64
            } else {
                return Err(anyhow!("无效的 QWord 值: {:?}", data));
            };
            key.set_value(actual_name, &v)?;
        }
        "String" => {
            let s = data.as_str().unwrap_or_default().to_string();
            key.set_value(actual_name, &s)?;
        }
        "ExpandString" => {
            let s = data.as_str().unwrap_or_default();
            let mut wide: Vec<u16> = s.encode_utf16().collect();
            wide.push(0);
            let bytes: Vec<u8> = wide.iter().flat_map(|w| w.to_le_bytes()).collect();
            key.set_raw_value(
                actual_name,
                &RegValue {
                    bytes,
                    vtype: REG_EXPAND_SZ,
                },
            )?;
        }
        "Binary" => {
            let bytes: Vec<u8> = if let Some(arr) = data.as_array() {
                arr.iter()
                    .filter_map(|v| v.as_u64().map(|n| n as u8))
                    .collect()
            } else {
                Vec::new()
            };
            key.set_raw_value(
                actual_name,
                &RegValue {
                    bytes,
                    vtype: REG_BINARY,
                },
            )?;
        }
        _ => return Err(anyhow!("不支持的注册表类型: {}", kind)),
    }

    // 写入后读回核对（防范 Win11 静默写保护，如 TaskbarDa）
    let verify = read_reg_snapshot(path, name, None)?;
    if !verify.value_existed {
        return Err(anyhow!(
            "写入后读回验证失败：值可能受 Windows 写保护 ({}\\{})",
            path,
            name
        ));
    }
    Ok(())
}

pub fn restore_reg_snapshot(snap: &RegSnapshot) -> Result<String> {
    if let (Some(rk), Some(false)) = (&snap.rollback_remove_key, snap.rollback_key_existed) {
        let (rh, rsub) = parse_hive_and_subkey(rk)?;
        let _ = rh.delete_subkey_all(&rsub);
        return Ok(format!("已删除新建键 {}", rk));
    }

    if snap.value_existed {
        if let (Some(kind), Some(data)) = (&snap.kind, &snap.data) {
            write_reg_value(&snap.path, &snap.name, kind, data)?;
            return Ok(format!("已恢复原值 ({} = {:?})", snap.name, data));
        }
    }

    let (hive, subkey) = parse_hive_and_subkey(&snap.path)?;
    let actual_name = normalize_value_name(&snap.name);
    if let Ok(key) = hive.open_subkey_with_flags(&subkey, KEY_SET_VALUE | KEY_READ) {
        let _ = key.delete_value(actual_name);
    }
    let verify = read_reg_snapshot(&snap.path, &snap.name, None)?;
    if verify.value_existed {
        return Err(anyhow!(
            "回滚删除未生效，值可能被外部策略锁定 ({}\\{})",
            snap.path,
            snap.name
        ));
    }
    Ok(format!("已删除新建值 {}", snap.name))
}

pub fn check_reg_matches(path: &str, name: &str, kind: &str, expected: &Value) -> bool {
    let Ok(snap) = read_reg_snapshot(path, name, None) else {
        return false;
    };
    if !snap.value_existed {
        return false;
    }
    let Some(actual) = snap.data else {
        return false;
    };
    match kind {
        "DWord" => {
            let exp = expected
                .as_i64()
                .map(|n| n as u32)
                .or_else(|| expected.as_u64().map(|n| n as u32));
            let act = actual.as_u64().map(|n| n as u32);
            exp.is_some() && exp == act
        }
        "QWord" => expected.as_u64() == actual.as_u64(),
        "String" | "ExpandString" => expected.as_str() == actual.as_str(),
        _ => expected == &actual,
    }
}
