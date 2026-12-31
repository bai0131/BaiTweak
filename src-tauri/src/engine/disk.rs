use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::Path;
use std::sync::Mutex;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DiskEntryItem {
    pub name: String,
    pub path: String,
    pub size_bytes: u64,
    pub is_dir: bool,
    pub file_count: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DiskAnalysisResult {
    pub root_path: String,
    pub total_scanned_bytes: u64,
    pub top_dirs: Vec<DiskEntryItem>,
    pub top_files: Vec<DiskEntryItem>,
}

fn dir_size_recursive(path: &Path, big_files: &Mutex<Vec<DiskEntryItem>>, min_big: u64) -> (u64, u64) {
    let Ok(rd) = fs::read_dir(path) else {
        return (0, 0);
    };
    let mut size = 0u64;
    let mut count = 0u64;

    for entry in rd.flatten() {
        let Ok(ft) = entry.file_type() else {
            continue;
        };
        if ft.is_symlink() {
            continue;
        }
        let p = entry.path();
        if ft.is_dir() {
            let (s, c) = dir_size_recursive(&p, big_files, min_big);
            size += s;
            count += c;
        } else if ft.is_file() {
            if let Ok(meta) = entry.metadata() {
                let len = meta.len();
                size += len;
                count += 1;
                if len >= min_big {
                    if let Ok(mut guard) = big_files.lock() {
                        guard.push(DiskEntryItem {
                            name: entry.file_name().to_string_lossy().to_string(),
                            path: p.to_string_lossy().to_string(),
                            size_bytes: len,
                            is_dir: false,
                            file_count: 1,
                        });
                    }
                }
            }
        }
    }
    (size, count)
}

pub fn analyze_directory(root: &str, min_file_mb: Option<u64>) -> DiskAnalysisResult {
    let root_path = Path::new(root);
    let min_big = min_file_mb.unwrap_or(100) * 1_048_576;
    let big_files = Mutex::new(Vec::<DiskEntryItem>::new());

    let entries: Vec<_> = fs::read_dir(root_path)
        .map(|rd| rd.flatten().collect())
        .unwrap_or_default();

    let mut top_dirs: Vec<DiskEntryItem> = entries
        .par_iter()
        .filter_map(|entry| {
            let ft = entry.file_type().ok()?;
            if ft.is_symlink() {
                return None;
            }
            let p = entry.path();
            let name = entry.file_name().to_string_lossy().to_string();
            if ft.is_dir() {
                let (size_bytes, file_count) = dir_size_recursive(&p, &big_files, min_big);
                Some(DiskEntryItem {
                    name,
                    path: p.to_string_lossy().to_string(),
                    size_bytes,
                    is_dir: true,
                    file_count,
                })
            } else if ft.is_file() {
                let len = entry.metadata().ok()?.len();
                if len >= min_big {
                    if let Ok(mut guard) = big_files.lock() {
                        guard.push(DiskEntryItem {
                            name: name.clone(),
                            path: p.to_string_lossy().to_string(),
                            size_bytes: len,
                            is_dir: false,
                            file_count: 1,
                        });
                    }
                }
                Some(DiskEntryItem {
                    name,
                    path: p.to_string_lossy().to_string(),
                    size_bytes: len,
                    is_dir: false,
                    file_count: 1,
                })
            } else {
                None
            }
        })
        .collect();

    let total_scanned_bytes: u64 = top_dirs.iter().map(|d| d.size_bytes).sum();
    top_dirs.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
    top_dirs.truncate(25);

    let mut top_files = big_files.into_inner().unwrap_or_default();
    top_files.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
    top_files.truncate(30);

    DiskAnalysisResult {
        root_path: root.to_string(),
        total_scanned_bytes,
        top_dirs,
        top_files,
    }
}
