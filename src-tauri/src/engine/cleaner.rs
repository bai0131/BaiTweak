use crate::engine::system::run_hidden;
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CleanCategory {
    pub id: String,
    pub name: String,
    pub desc: String,
    pub path_hint: String,
    pub size_bytes: u64,
    pub file_count: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CleanResult {
    pub freed_bytes: u64,
    pub deleted_files: u64,
    pub skipped_files: u64,
    pub details: Vec<String>,
}

fn dir_stats(path: &Path) -> (u64, u64) {
    let mut size = 0u64;
    let mut count = 0u64;
    let Ok(entries) = fs::read_dir(path) else {
        return (0, 0);
    };
    for entry in entries.flatten() {
        let p = entry.path();
        if let Ok(meta) = entry.metadata() {
            if meta.is_dir() {
                let (s, c) = dir_stats(&p);
                size += s;
                count += c;
            } else {
                size += meta.len();
                count += 1;
            }
        }
    }
    (size, count)
}

fn clean_dir_contents(path: &Path) -> (u64, u64, u64) {
    let mut freed = 0u64;
    let mut deleted = 0u64;
    let mut skipped = 0u64;
    let Ok(entries) = fs::read_dir(path) else {
        return (0, 0, 0);
    };
    for entry in entries.flatten() {
        let p = entry.path();
        if let Ok(meta) = entry.metadata() {
            if meta.is_dir() {
                let (f, d, s) = clean_dir_contents(&p);
                freed += f;
                deleted += d;
                skipped += s;
                let _ = fs::remove_dir(&p);
            } else {
                let len = meta.len();
                if fs::remove_file(&p).is_ok() {
                    freed += len;
                    deleted += 1;
                } else {
                    skipped += 1;
                }
            }
        }
    }
    (freed, deleted, skipped)
}

fn target_dirs() -> Vec<(&'static str, &'static str, &'static str, PathBuf)> {
    let mut list = Vec::new();
    if let Ok(temp) = std::env::var("TEMP") {
        list.push((
            "user_temp",
            "用户临时文件",
            "当前用户的临时安装与程序缓存文件",
            PathBuf::from(temp),
        ));
    }
    list.push((
        "win_temp",
        "Windows 系统临时文件",
        "C:\\Windows\\Temp 下的系统级临时文件",
        PathBuf::from(r"C:\Windows\Temp"),
    ));
    list.push((
        "win_update_cache",
        "Windows 更新下载缓存",
        "SoftwareDistribution\\Download 中残留的旧更新包",
        PathBuf::from(r"C:\Windows\SoftwareDistribution\Download"),
    ));
    list.push((
        "prefetch",
        "预读取缓存 (Prefetch)",
        "C:\\Windows\\Prefetch 中长期累积的旧应用预读记录",
        PathBuf::from(r"C:\Windows\Prefetch"),
    ));
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        list.push((
            "crash_dumps",
            "应用崩溃转储日志",
            "程序崩溃后生成的 .dmp 转储文件",
            PathBuf::from(&local).join("CrashDumps"),
        ));
        list.push((
            "wer_reports",
            "Windows 错误报告缓存",
            "已归档的系统错误报告与诊断包",
            PathBuf::from(&local).join(r"Microsoft\Windows\WER\ReportArchive"),
        ));
        list.push((
            "d3d_shader_cache",
            "DirectX 着色器缓存",
            "游戏与图形应用累积的 DX 着色器缓存（重建无害）",
            PathBuf::from(&local).join("D3DSCache"),
        ));
        list.push((
            "thumb_cache",
            "资源管理器缩略图缓存",
            "Explorer 文件夹图片/视频缩略图数据库",
            PathBuf::from(&local).join(r"Microsoft\Windows\Explorer"),
        ));
    }
    list
}

pub fn scan_junk() -> Vec<CleanCategory> {
    target_dirs()
        .into_iter()
        .map(|(id, name, desc, path)| {
            let (size_bytes, file_count) = if path.exists() {
                dir_stats(&path)
            } else {
                (0, 0)
            };
            CleanCategory {
                id: id.to_string(),
                name: name.to_string(),
                desc: desc.to_string(),
                path_hint: path.to_string_lossy().to_string(),
                size_bytes,
                file_count,
            }
        })
        .collect()
}

pub fn execute_clean(ids: &[String]) -> CleanResult {
    let mut freed_bytes = 0u64;
    let mut deleted_files = 0u64;
    let mut skipped_files = 0u64;
    let mut details = Vec::new();

    for (id, name, _, path) in target_dirs() {
        if !ids.iter().any(|x| x == id) {
            continue;
        }
        if !path.exists() {
            details.push(format!("{}：目录不存在，跳过", name));
            continue;
        }
        let (f, d, s) = clean_dir_contents(&path);
        freed_bytes += f;
        deleted_files += d;
        skipped_files += s;
        details.push(format!(
            "{}：释放 {:.1} MB（删除 {} 个，占用跳过 {} 个）",
            name,
            f as f64 / 1_048_576.0,
            d,
            s
        ));
    }

    CleanResult {
        freed_bytes,
        deleted_files,
        skipped_files,
        details,
    }
}

pub fn run_maintenance_action(action: &str) -> Result<String> {
    match action {
        "flush_dns" => {
            let (c, out, err) = run_hidden("ipconfig", &["/flushdns"])?;
            Ok(format!("退出码 {}\n{}\n{}", c, out.trim(), err.trim()))
        }
        "reset_winsock" => {
            let (c, out, err) = run_hidden("netsh", &["winsock", "reset"])?;
            Ok(format!(
                "Winsock 重置完成（退出码 {}，重启电脑后生效）\n{}\n{}",
                c,
                out.trim(),
                err.trim()
            ))
        }
        "sfc_verify" => {
            let (c, out, err) = run_hidden("sfc", &["/verifyonly"])?;
            Ok(format!("SFC 只读扫描完成（退出码 {}）\n{}\n{}", c, out.trim(), err.trim()))
        }
        "dism_scan" => {
            let (c, out, err) = run_hidden("dism", &["/Online", "/Cleanup-Image", "/ScanHealth"])?;
            Ok(format!("DISM 健康扫描完成（退出码 {}）\n{}\n{}", c, out.trim(), err.trim()))
        }
        "hibernate_off" => {
            let (c, out, err) = run_hidden("powercfg", &["/h", "off"])?;
            Ok(format!("关闭休眠完成（退出码 {}）\n{}\n{}", c, out.trim(), err.trim()))
        }
        "hibernate_on" => {
            let (c, out, err) = run_hidden("powercfg", &["/h", "on"])?;
            Ok(format!("开启休眠完成（退出码 {}）\n{}\n{}", c, out.trim(), err.trim()))
        }
        "empty_recycle_bin" => {
            let (c, out, err) = run_hidden(
                "powershell.exe",
                &[
                    "-NoProfile",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-Command",
                    "Clear-RecycleBin -Force -ErrorAction SilentlyContinue",
                ],
            )?;
            Ok(format!("已清空回收站（退出码 {}）{} {}", c, out.trim(), err.trim()))
        }
        "rebuild_icon_cache" => {
            let (c, out, err) = run_hidden("ie4uinit.exe", &["-show"])?;
            Ok(format!("已触发图标缓存刷新（退出码 {}）{} {}", c, out.trim(), err.trim()))
        }
        _ => anyhow::bail!("未知维护动作: {}", action),
    }
}
