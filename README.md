# BaiTweak (v0.2.0)

> 基于 **Rust + Tauri 2 + Material Design 3** 构建的现代化、全功能、可回滚 Windows 10/11 系统工具箱。  
> 由原 **BaiWindowsTools**（PowerShell + WPF 架构）全面推倒重构升级而来，绿色便携版仅 **~3.7 MB**。

---

## 为什么重构为 v0.2.0？

相比旧版（WPF + PowerShell 5.1 + 跨进程命名管道，安装包约 69 MB），全新 **BaiTweak v0.2.0** 做了彻底的架构升级：

- **极致轻量与秒开**：Rust 原生后端 + Tauri 2 复用系统 WebView2，可执行文件仅 **3.7 MB**，无外部运行时负担。
- **彻底告别脚本黑盒**：所有注册表、服务、计划任务、电源计划、磁盘扫描与网络探测均由 Rust 原生直接调用，消除编码乱码与跨进程开销。
- **Material Design 3 动态取色界面**：无边框大圆角窗口，支持 6 粒预设种子色 + 任意自选色盘实时生成整套 tonal 色板，支持深浅色无缝切换。
- **原子事务账本与可逆承诺**：每项系统优化写入前自动捕获原值快照，写入后读回核对（防范 Windows 11 静默写保护），支持单项回滚、整组预设撤销与 **Windows 更新漂移检测**。

---

## 8 大核心功能板块

| 板块 | 核心能力 |
|---|---|
| **1. 系统概览与硬件诊断** | CPU / 内存 / 磁盘实时监控、主板 / BIOS / 多显卡 / 内存条规格与**笔记本电池健康度（满充 vs 设计容量）**、系统更新漂移检测、一键创建系统还原点 |
| **2. 系统优化与外观自定义（102 项）** | 覆盖隐私与遥测、AI / Copilot / Recall 屏蔽、安全加固、服务降级、计划任务整夹禁用、电源计划导入（AMD / Intel `.pow`）、`Win32PrioritySeparation` 13 档 CPU 调度、禁止 Windows Update 推驱动、Office 遥测关闭、任务栏与资源管理器定制（Win11 经典右键菜单、文件扩展名等）、一键重启资源管理器 |
| **3. 配置预设与迁移** | 内置 **9 套一键预设**（隐私基础/完整、AI 全家关闭、游戏优化、资源管理器/任务栏顺手包等），支持**一键应用**与**一键撤销预设**，支持个人配置 JSON 导出与导入重放 |
| **4. 垃圾清理与磁盘大文件分析** | 扫描并清理 8 类系统/更新/DirectX 着色器/缩略图/崩溃转储缓存；内置清空回收站、重建图标缓存、刷新 DNS、重置 Winsock、SFC、DISM、休眠开关；内置 **Rust `rayon` 多线程并发扫盘**，快速定位 Top 大目录与大文件 |
| **5. 网络、DNS 测速与 Wi-Fi** | 6 家主流公共 DNS 异步并发延迟测速、按网卡一键切换 DNS / 恢复 DHCP、Hosts 文件编辑（保存前自动备份）、一键提取本机全部已保存 Wi-Fi 密码 |
| **6. 软件、启动项与右键菜单** | WinGet 常用装机与全量升级、已安装软件列表与卸载、UWP 预装应用白名单保护卸载、开机启动项无损禁用与恢复、第三方右键菜单（`LegacyDisable`）无损隐藏与恢复、基于 Restart Manager 的**文件占用检测与解锁** |
| **7. 历史与回滚账本** | 每次修改逐项记录原值快照并原子落盘，支持单条精确还原与一键瘦身清理已还原旧记录 |
| **8. 日志与设置** | MD3 动态种子色与明暗模式切换、安全执行偏好（批量前自动还原点 / 高风险二次确认 / 外观项提示重启外壳）、配置与账本目录快捷打开、实时引擎日志与 **GitHub Releases 检查更新** |

---

## 使用方式

### 绿色便携版（推荐）
下载 Release 中的便携包并解压，直接双击 `BaiTweak.exe` 即可运行（首次启动会请求管理员权限）。  
目录下带有 `portable.marker` 时，事务账本默认保存在同目录 `state/journal.json`，不污染系统盘。

### 本地开发与编译

前置环境：
- Node.js 20+
- Rust（推荐 `x86_64-pc-windows-gnu` + WinLibs MinGW-w64，或 `x86_64-pc-windows-msvc` + VS C++ Build Tools）

```powershell
# 安装前端依赖
npm install

# 开发模式启动
npm run tauri dev

# 构建精简 Release 可执行文件（约 3.7 MB）
npx tauri build --no-bundle
```

构建产物位于 `src-tauri/target/release/baitweak.exe`，配合根目录下的 `config/` 即可运行。

---

## 项目结构

```text
BaiTweak/
├─ config/                    # 102 项调优目录、9 套预设与 AMD/Intel 电源计划 (.pow)
├─ src/                       # React + TypeScript + MD3 动态取色前端
│  ├─ App.tsx                 # 8 大板块完整界面
│  ├─ api.ts                  # Tauri IPC 类型化调用层
│  ├─ theme.ts                # MD3 动态 tonal 色板生成引擎
│  └─ styles.css              # 无边框大圆角 MD3 样式体系
└─ src-tauri/                 # Rust 原生后端
   ├─ src/
   │  ├─ catalog.rs           # 目录与预设解析器
   │  ├─ journal.rs           # 原子事务账本与配置迁移
   │  ├─ lib.rs               # 40 个 Tauri 原生命令注册
   │  └─ engine/              # registry / system / cleaner / disk / network / apps / context_menu / extras
   └─ tauri.conf.json         # Tauri 2 窗口与打包配置
```

## 致谢与参考

部分 Windows 注册表取值、策略路径与工具设计灵感参考了开源社区项目（`optimizerDuck`、`RyTuneX`、`WinUtil`、`Winhance`、`Sparkle`、`ContextMenuManager`、`dua-cli` 等），全部代码均为本项目独立重写实现。
