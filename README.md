# BaiTweak

基于 **Rust + Tauri 2 + Material Design 3** 构建的轻量级 Windows 10/11 系统优化与维护工具箱（绿色便携版仅 ~3.7 MB）。

## 核心功能

- **系统概览与硬件诊断**：CPU / 内存 / 磁盘实时监控、主板/BIOS/多显卡/内存条与笔记本电池健康报告、系统更新漂移检测、一键创建系统还原点。
- **102 项可逆优化与自定义**：覆盖隐私遥测、AI/Copilot 屏蔽、安全加固、服务降级、计划任务、电源计划导入（`.pow`）、游戏低延迟、任务栏与资源管理器定制（经典右键菜单、扩展名等），全部写入前自动捕获原值快照。
- **配置预设与迁移**：内置 9 套一键预设，支持整组应用与撤销，支持个人配置 JSON 导出与导入。
- **垃圾清理与磁盘大文件分析**：8 类系统/着色器缓存扫描释放、快捷修复工具（SFC / DISM / Winsock / 休眠 / 回收站），以及 Rust 多线程并发扫盘。
- **网络、DNS 与 Wi-Fi**：6 家公共 DNS 异步并发测速与切换、DHCP 恢复、Hosts 编辑器（自动备份）、本机已保存 Wi-Fi 密码查看。
- **软件与系统项管理**：WinGet 常用装机与全量升级、已安装软件卸载、UWP 白名单保护卸载、开机启动项无损启禁、第三方右键菜单无损隐藏、文件占用检测与解锁。
- **动态主题与检查更新**：Material Design 3 动态种子色取色、明暗模式切换、自定义 GitHub Releases 检查更新。

## 本地开发与构建

前置环境：Node.js 20+、Rust (`x86_64-pc-windows-gnu` 或 `msvc`)。

```powershell
npm install
npm run tauri build -- --no-bundle
```

产物位于 `src-tauri/target/release/baitweak.exe`。
