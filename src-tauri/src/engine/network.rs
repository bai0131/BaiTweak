use crate::engine::system::run_hidden;
use anyhow::{anyhow, Result};
use serde::{Deserialize, Serialize};
use std::fs;
use std::net::SocketAddr;
use std::time::Instant;
use tokio::net::TcpStream;
use tokio::time::{timeout, Duration};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DnsBenchmarkItem {
    pub name: String,
    pub primary: String,
    pub secondary: String,
    pub latency_ms: Option<u64>,
    pub reachable: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NetworkAdapterInfo {
    pub name: String,
    pub status: String,
}

pub async fn benchmark_dns_providers() -> Vec<DnsBenchmarkItem> {
    let providers = vec![
        ("阿里 DNS", "223.5.5.5", "223.6.6.6"),
        ("腾讯 DNSPod", "119.29.29.29", "182.254.116.116"),
        ("114 DNS", "114.114.114.114", "114.114.115.115"),
        ("Cloudflare", "1.1.1.1", "1.0.0.1"),
        ("Google DNS", "8.8.8.8", "8.8.4.4"),
        ("Quad9 安全", "9.9.9.9", "149.112.112.112"),
    ];

    let mut handles = Vec::new();
    for (name, primary, secondary) in providers {
        let name = name.to_string();
        let primary = primary.to_string();
        let secondary = secondary.to_string();
        handles.push(tokio::spawn(async move {
            let addr_str = format!("{}:53", primary);
            let latency_ms = if let Ok(addr) = addr_str.parse::<SocketAddr>() {
                let start = Instant::now();
                match timeout(Duration::from_millis(1200), TcpStream::connect(addr)).await {
                    Ok(Ok(_)) => Some(start.elapsed().as_millis() as u64),
                    _ => None,
                }
            } else {
                None
            };
            DnsBenchmarkItem {
                name,
                primary,
                secondary,
                reachable: latency_ms.is_some(),
                latency_ms,
            }
        }));
    }

    let mut results = Vec::new();
    for h in handles {
        if let Ok(item) = h.await {
            results.push(item);
        }
    }
    results.sort_by_key(|r| r.latency_ms.unwrap_or(u64::MAX));
    results
}

pub fn list_network_adapters() -> Result<Vec<NetworkAdapterInfo>> {
    let (_, out, _) = run_hidden("netsh", &["interface", "show", "interface"])?;
    let mut adapters = Vec::new();
    for line in out.lines().skip(3) {
        let cols: Vec<&str> = line.split_whitespace().collect();
        if cols.len() >= 4 {
            let status = cols[1].to_string();
            let name = cols[3..].join(" ");
            if !name.is_empty() {
                adapters.push(NetworkAdapterInfo { name, status });
            }
        }
    }
    Ok(adapters)
}

pub fn set_adapter_dns(adapter_name: &str, primary: &str, secondary: Option<&str>) -> Result<String> {
    if primary.eq_ignore_ascii_case("dhcp") {
        let (c, _, err) = run_hidden(
            "netsh",
            &[
                "interface",
                "ip",
                "set",
                "dns",
                &format!("name={}", adapter_name),
                "source=dhcp",
            ],
        )?;
        if c != 0 {
            return Err(anyhow!("恢复 DHCP DNS 失败: {}", err.trim()));
        }
        return Ok(format!("网卡「{}」已恢复自动获取 DNS (DHCP)", adapter_name));
    }

    let (c1, _, err1) = run_hidden(
        "netsh",
        &[
            "interface",
            "ip",
            "set",
            "dns",
            &format!("name={}", adapter_name),
            "static",
            primary,
        ],
    )?;
    if c1 != 0 {
        return Err(anyhow!("设置主 DNS 失败: {}", err1.trim()));
    }
    if let Some(sec) = secondary {
        if !sec.is_empty() {
            let _ = run_hidden(
                "netsh",
                &[
                    "interface",
                    "ip",
                    "add",
                    "dns",
                    &format!("name={}", adapter_name),
                    sec,
                    "index=2",
                ],
            );
        }
    }
    Ok(format!(
        "网卡「{}」已切换 DNS 为 {} / {}",
        adapter_name,
        primary,
        secondary.unwrap_or("-")
    ))
}

const HOSTS_PATH: &str = r"C:\Windows\System32\drivers\etc\hosts";

pub fn read_hosts_file() -> Result<String> {
    Ok(fs::read_to_string(HOSTS_PATH)?)
}

pub fn save_hosts_file(content: &str) -> Result<String> {
    let backup = r"C:\Windows\System32\drivers\etc\hosts.baitweak.bak";
    let _ = fs::copy(HOSTS_PATH, backup);
    fs::write(HOSTS_PATH, content)?;
    let _ = run_hidden("ipconfig", &["/flushdns"]);
    Ok("Hosts 已保存（原文件已备份为 hosts.baitweak.bak）并刷新 DNS 缓存".to_string())
}
