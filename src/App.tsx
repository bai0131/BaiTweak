import { useEffect, useMemo, useRef, useState } from "react";
import { getCurrentWindow } from "@tauri-apps/api/window";
import {
  ArrowRight,
  BatteryCharging,
  Check,
  Clock,
  Cog,
  Copy,
  Cpu,
  Download,
  ExternalLink,
  FolderOpen,
  Gamepad2,
  Globe,
  HardDrive,
  History,
  Home,
  Layers,
  LayoutGrid,
  Lock,
  Minus,
  Monitor,
  Moon,
  Package,
  Palette,
  RefreshCw,
  RotateCcw,
  Save,
  Search,
  Settings,
  Shield,
  ShieldCheck,
  Sliders,
  Sparkles,
  Square,
  Sun,
  Terminal,
  Trash2,
  Undo2,
  Wifi,
  Wrench,
  X,
  Zap,
} from "lucide-react";
import {
  api,
  AppPathsInfo,
  CatalogDocument,
  CatalogModule,
  CatalogProfile,
  CleanCategory,
  ContextMenuItem,
  DiskAnalysisResult,
  DnsBenchmarkItem,
  FileLockProcess,
  HardwareDetails,
  InstalledSoftware,
  JournalDocument,
  ModuleRuntimeStatus,
  NetworkAdapterInfo,
  StartupItem,
  SystemOverview,
  UpdateCheckResult,
  UwpAppItem,
  WifiCredential,
  WingetPackage,
} from "./api";
import { applyMd3Palette, hexToHue, SEED_PRESETS } from "./theme";
import appIcon from "./assets/app-icon.png";

type ViewId =
  | "overview"
  | "modules"
  | "presets"
  | "cleaner"
  | "network"
  | "apps"
  | "history"
  | "settings";

type AppsSubTab = "winget" | "installed" | "uwp" | "startup" | "context" | "lock";

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1048576) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1073741824) return `${(bytes / 1048576).toFixed(1)} MB`;
  return `${(bytes / 1073741824).toFixed(2)} GB`;
}

function formatUptime(sec: number): string {
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  return `${h} 小时 ${m} 分`;
}

function Md3Switch({
  checked,
  onChange,
  disabled,
}: {
  checked: boolean;
  onChange: () => void;
  disabled?: boolean;
}) {
  return (
    <button
      type="button"
      role="switch"
      className="md3-switch"
      aria-checked={checked}
      disabled={disabled}
      onClick={onChange}
    >
      <span className="track" />
      <span className="thumb">{checked && <Check size={13} strokeWidth={3} />}</span>
    </button>
  );
}

function CategoryIcon({ category }: { category: string }) {
  switch (category) {
    case "REG": return <Shield size={20} />;
    case "SEC": return <Lock size={20} />;
    case "AI":  return <Sparkles size={20} />;
    case "SVC": return <Cog size={20} />;
    case "TSK": return <Clock size={20} />;
    case "PWR": return <BatteryCharging size={20} />;
    case "NET": return <Wifi size={20} />;
    case "APP": return <Package size={20} />;
    case "MNT": return <Wrench size={20} />;
    case "UI":  return <Monitor size={20} />;
    case "GAM": return <Gamepad2 size={20} />;
    case "SYS": return <Terminal size={20} />;
    default:    return <Sliders size={20} />;
  }
}

export default function App() {
  // MD3 动态主题状态
  const [hue, setHue] = useState<number>(() => Number(localStorage.getItem("bt_hue") || 262));
  const [isDark, setIsDark] = useState<boolean>(() => localStorage.getItem("bt_dark") === "true");
  const [customSeedText, setCustomSeedText] = useState<string>("");
  const seedLabel = useMemo(() => {
    const preset = SEED_PRESETS.find((s) => s.hue === hue);
    return preset ? preset.name : customSeedText || `色相 ${hue}°`;
  }, [hue, customSeedText]);
  const [isMaximized, setIsMaximized] = useState<boolean>(false);

  // 执行与安全偏好设置
  const [autoRestorePoint, setAutoRestorePoint] = useState<boolean>(() => localStorage.getItem("bt_auto_rp") === "true");
  const [confirmHighRisk, setConfirmHighRisk] = useState<boolean>(() => localStorage.getItem("bt_confirm_hr") !== "false");
  const [promptExplorer, setPromptExplorer] = useState<boolean>(() => localStorage.getItem("bt_prompt_exp") !== "false");
  const [appPaths, setAppPaths] = useState<AppPathsInfo | null>(null);
  const [updateRepo, setUpdateRepo] = useState<string>(() => localStorage.getItem("bt_update_repo") || "bai0131/BaiWindowsTools");
  const [updateResult, setUpdateResult] = useState<UpdateCheckResult | null>(null);
  const [checkingUpdate, setCheckingUpdate] = useState<boolean>(false);

  useEffect(() => {
    localStorage.setItem("bt_auto_rp", String(autoRestorePoint));
    localStorage.setItem("bt_confirm_hr", String(confirmHighRisk));
    localStorage.setItem("bt_prompt_exp", String(promptExplorer));
    localStorage.setItem("bt_update_repo", updateRepo);
  }, [autoRestorePoint, confirmHighRisk, promptExplorer, updateRepo]);

  useEffect(() => {
    const win = getCurrentWindow();
    win.isMaximized().then(setIsMaximized).catch(() => {});
    const unlisten = win.onResized(() => {
      win.isMaximized().then(setIsMaximized).catch(() => {});
    });
    return () => {
      unlisten.then((fn) => fn()).catch(() => {});
    };
  }, []);

  useEffect(() => {
    applyMd3Palette(hue, isDark);
    localStorage.setItem("bt_hue", String(hue));
    localStorage.setItem("bt_dark", String(isDark));
  }, [hue, isDark]);

  // 导航与全局搜索
  const [view, setView] = useState<ViewId>("overview");
  const [search, setSearch] = useState("");
  const [filterKey, setFilterKey] = useState("ALL");
  const searchInputRef = useRef<HTMLInputElement>(null);

  // 核心后端数据
  const [overview, setOverview] = useState<SystemOverview | null>(null);
  const [hwDetails, setHwDetails] = useState<HardwareDetails | null>(null);
  const [catalog, setCatalog] = useState<CatalogDocument | null>(null);
  const [profiles, setProfiles] = useState<CatalogProfile[]>([]);
  const [statuses, setStatuses] = useState<Record<string, ModuleRuntimeStatus>>({});
  const [journal, setJournal] = useState<JournalDocument | null>(null);

  // 待应用队列（拨动 MD3 开关加入，点 FAB 整批提交）
  const [pendingQueue, setPendingQueue] = useState<string[]>([]);
  const [choiceSelections, setChoiceSelections] = useState<Record<string, number>>({});
  const [importJson, setImportJson] = useState("");
  const [busy, setBusy] = useState(false);
  const [snack, setSnack] = useState("");
  const [logs, setLogs] = useState<string>("BaiTweak v0.2.0 Rust 原生内核就绪");

  // 清理与磁盘
  const [junkList, setJunkList] = useState<CleanCategory[]>([]);
  const [selectedJunk, setSelectedJunk] = useState<string[]>([]);
  const [diskRoot, setDiskRoot] = useState("C:\\");
  const [diskMinMb, setDiskMinMb] = useState(100);
  const [diskResult, setDiskResult] = useState<DiskAnalysisResult | null>(null);

  // 网络与 Wi-Fi
  const [dnsResults, setDnsResults] = useState<DnsBenchmarkItem[]>([]);
  const [adapters, setAdapters] = useState<NetworkAdapterInfo[]>([]);
  const [selectedAdapter, setSelectedAdapter] = useState("");
  const [hostsText, setHostsText] = useState("");
  const [wifiList, setWifiList] = useState<WifiCredential[]>([]);

  // 软件与系统项
  const [appsTab, setAppsTab] = useState<AppsSubTab>("winget");
  const [wingetPkgs, setWingetPkgs] = useState<WingetPackage[]>([]);
  const [installedApps, setInstalledApps] = useState<InstalledSoftware[]>([]);
  const [uwpApps, setUwpApps] = useState<UwpAppItem[]>([]);
  const [startups, setStartups] = useState<StartupItem[]>([]);
  const [contextMenus, setContextMenus] = useState<ContextMenuItem[]>([]);
  const [appSearch, setAppSearch] = useState("");
  const [lockPath, setLockPath] = useState("");
  const [lockProcs, setLockProcs] = useState<FileLockProcess[]>([]);

  function showSnack(msg: string) {
    setSnack(msg);
    setLogs((prev) => `${new Date().toLocaleTimeString()}  ${msg}\n${prev}`.slice(0, 8000));
  }

  async function refreshCore() {
    try {
      const [ov, cat, prof, stList, j, paths] = await Promise.all([
        api.getSystemOverview(),
        api.getCatalog(),
        api.getProfiles(),
        api.getModulesStatus(),
        api.getJournal(),
        api.getAppPaths(),
      ]);
      setOverview(ov);
      setCatalog(cat);
      setProfiles(prof.profiles);
      const map: Record<string, ModuleRuntimeStatus> = {};
      stList.forEach((s) => (map[s.id] = s));
      setStatuses(map);
      setJournal(j);
      setAppPaths(paths);
    } catch (e) {
      showSnack(`初始化失败: ${String(e)}`);
    }
  }

  useEffect(() => {
    refreshCore();
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "k") {
        e.preventDefault();
        setView("modules");
        setTimeout(() => searchInputRef.current?.focus(), 30);
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  const stats = useMemo(() => {
    const vals = Object.values(statuses);
    const total = catalog?.modules.length ?? 0;
    const applied = vals.filter((s) => s.status === "applied").length;
    const drifted = vals.filter((s) => s.status === "drifted").length;
    const notApplied = vals.filter((s) => s.status === "not_applied" || s.status === "partial").length;
    const unknown = Math.max(0, total - applied - drifted - notApplied);
    return { total, applied, drifted, notApplied, unknown };
  }, [statuses, catalog]);

  const activeTxCount = useMemo(
    () => journal?.entries.filter((e) => e.action === "apply" && e.status === "applied").length ?? 0,
    [journal]
  );

  // 过滤模块列表
  const filteredModules = useMemo(() => {
    if (!catalog) return [];
    const q = search.trim().toLowerCase();
    return catalog.modules.filter((m) => {
      if (filterKey === "OPTIMIZE" && m.nature !== "optimize") return false;
      if (filterKey === "CUSTOMIZE" && m.nature === "optimize") return false;
      if (filterKey === "DRIFT" && statuses[m.id]?.status !== "drifted") return false;
      if (!["ALL", "OPTIMIZE", "CUSTOMIZE", "DRIFT"].includes(filterKey) && m.category !== filterKey) {
        return false;
      }
      if (!q) return true;
      return (
        m.id.toLowerCase().includes(q) ||
        m.name.toLowerCase().includes(q) ||
        m.desc.toLowerCase().includes(q)
      );
    });
  }, [catalog, filterKey, search, statuses]);

  function toggleQueue(moduleId: string) {
    setPendingQueue((prev) =>
      prev.includes(moduleId) ? prev.filter((x) => x !== moduleId) : [...prev, moduleId]
    );
  }

  async function applyQueuedModules() {
    if (pendingQueue.length === 0) {
      showSnack("待应用清单为空，请先在优化模块页拨动开关加入");
      return;
    }
    const targets = (catalog?.modules ?? []).filter((m) => pendingQueue.includes(m.id));
    if (confirmHighRisk && targets.some((m) => m.risk === "high")) {
      const ok = window.confirm("待应用清单中包含高风险模块，确定继续写入系统吗？");
      if (!ok) return;
    }
    setBusy(true);
    try {
      if (autoRestorePoint) {
        await api.createRestorePoint("BaiTweak 批量应用前自动还原点").catch(() => {});
      }
      const list = await api.applyModulesBatch(pendingQueue);
      setPendingQueue([]);
      const needsExp = targets.some((m) => m.needsExplorerRestart);
      showSnack(
        needsExp && promptExplorer
          ? `已写入 ${list.length} 项变更（含外观项，建议点击右上角重启资源管理器生效）`
          : `已整批写入 ${list.length} 项变更并记入事务账本`
      );
      await refreshCore();
    } catch (e) {
      showSnack(`批量应用失败: ${String(e)}`);
    } finally {
      setBusy(false);
    }
  }

  async function handleApplySingle(m: CatalogModule) {
    setBusy(true);
    try {
      let overrides: Record<string, unknown> | undefined;
      const choiceOp = m.ops.find((op) => Array.isArray(op.choices));
      if (choiceOp && choiceSelections[choiceOp.operationId] !== undefined) {
        overrides = { [choiceOp.operationId]: { data: choiceSelections[choiceOp.operationId] } };
      }
      const entry = await api.applyModule(m.id, overrides);
      showSnack(`${m.name} 执行完成：${entry.status}`);
      await refreshCore();
    } catch (e) {
      showSnack(`应用失败: ${String(e)}`);
    } finally {
      setBusy(false);
    }
  }

  async function handleRollback(entryId: string) {
    setBusy(true);
    try {
      const res = await api.rollbackTransaction(entryId);
      showSnack(`回滚完成：${res.moduleName} (${res.status})`);
      await refreshCore();
    } catch (e) {
      showSnack(`回滚失败: ${String(e)}`);
    } finally {
      setBusy(false);
    }
  }

  async function handleScanJunk() {
    setBusy(true);
    try {
      const res = await api.scanJunk();
      setJunkList(res);
      setSelectedJunk(res.filter((x) => x.sizeBytes > 0).map((x) => x.id));
      showSnack("垃圾与缓存扫描完成");
    } finally {
      setBusy(false);
    }
  }

  async function loadNetwork() {
    setBusy(true);
    try {
      const [dns, adp, hosts] = await Promise.all([
        api.benchmarkDns(),
        api.listAdapters(),
        api.readHosts().catch(() => ""),
      ]);
      setDnsResults(dns);
      setAdapters(adp);
      if (adp.length > 0 && !selectedAdapter) setSelectedAdapter(adp[0].name);
      setHostsText(hosts);
    } finally {
      setBusy(false);
    }
  }

  async function loadAppsTab(tab: AppsSubTab) {
    setAppsTab(tab);
    if (tab === "lock") return;
    setBusy(true);
    try {
      if (tab === "winget") setWingetPkgs(await api.listWingetPackages());
      if (tab === "installed") setInstalledApps(await api.listInstalledSoftware());
      if (tab === "uwp") setUwpApps(await api.listUwpApps());
      if (tab === "startup") setStartups(await api.listStartup());
      if (tab === "context") setContextMenus(await api.listContextMenu());
    } catch (e) {
      showSnack(`加载失败: ${String(e)}`);
    } finally {
      setBusy(false);
    }
  }

  // Donut 圆环计算（周长 = 2 * PI * 54 ≈ 339.3）
  const circ = 339.3;
  const appliedArc = stats.total ? (stats.applied / stats.total) * circ : 0;
  const notAppliedArc = stats.total ? (stats.notApplied / stats.total) * circ : 0;

  return (
    <div className={`app-window ${isMaximized ? "maximized" : ""}`}>
      {/* 一体化可拖拽顶栏 */}
      <header
        className="topbar"
        data-tauri-drag-region
        onDoubleClick={(e) => {
          if ((e.target as HTMLElement).closest("button, input, select")) return;
          getCurrentWindow().toggleMaximize().catch(() => {});
        }}
      >
        <img src={appIcon} alt="BaiTweak" className="app-mark-img" data-tauri-drag-region />
        <span className="t-name" data-tauri-drag-region>BaiTweak</span>
        <span className="t-ver" data-tauri-drag-region>v0.2.0</span>
        <span className={`t-ver ${overview?.isAdmin ? "admin" : ""}`} data-tauri-drag-region>
          {overview?.isAdmin ? "管理员模式" : "普通权限"}
        </span>

        <div className="t-search">
          <Search size={15} />
          <input
            ref={searchInputRef}
            placeholder="搜索 102 个模块、预设..."
            value={search}
            onChange={(e) => {
              setSearch(e.target.value);
              if (view !== "modules") setView("modules");
            }}
          />
          <kbd>Ctrl K</kbd>
        </div>

        <div className="topbar-tools">
          {SEED_PRESETS.map((s) => (
            <button
              key={s.name}
              className={`seed-mini ${hue === s.hue ? "active" : ""}`}
              style={{ background: s.swatch }}
              title={`切换种子色：${s.name}`}
              onClick={() => {
                setHue(s.hue);
                setCustomSeedText("");
              }}
            />
          ))}
          <button className="mode-pill" onClick={() => setIsDark((d) => !d)}>
            {isDark ? <Sun size={15} /> : <Moon size={15} />}
            <span>{isDark ? "浅色" : "深色"}</span>
          </button>
        </div>

        <div className="win-controls">
          <button title="最小化" onClick={() => getCurrentWindow().minimize().catch(() => {})}>
            <Minus size={15} />
          </button>
          <button title={isMaximized ? "还原" : "最大化"} onClick={() => getCurrentWindow().toggleMaximize().catch(() => {})}>
            <Square size={13} />
          </button>
          <button className="close" title="关闭" onClick={() => getCurrentWindow().close().catch(() => {})}>
            <X size={16} />
          </button>
        </div>
      </header>

      <div className="shell">
        {/* MD3 左侧导航抽屉 */}
        <nav className="drawer">
          <div className="d-head">
            <div className="h1">BaiTweak</div>
            <div className="h2">
              {stats.total} 个模块 · {profiles.length} 套预设
              <br />
              Rust + Tauri 2 原生内核
            </div>
          </div>

          <button className={`nav-item ${view === "overview" ? "active" : ""}`} onClick={() => setView("overview")}>
            <Home size={19} /> 概览
          </button>
          <button className={`nav-item ${view === "modules" ? "active" : ""}`} onClick={() => setView("modules")}>
            <LayoutGrid size={19} /> 优化与自定义
            <span className="badge soft">{stats.total}</span>
          </button>
          <button className={`nav-item ${view === "presets" ? "active" : ""}`} onClick={() => setView("presets")}>
            <Sliders size={19} /> 配置预设
            <span className="badge soft">{profiles.length}</span>
          </button>
          <button
            className={`nav-item ${view === "cleaner" ? "active" : ""}`}
            onClick={() => {
              setView("cleaner");
              if (junkList.length === 0) handleScanJunk();
            }}
          >
            <Trash2 size={19} /> 清理与磁盘
          </button>
          <button
            className={`nav-item ${view === "network" ? "active" : ""}`}
            onClick={() => {
              setView("network");
              if (dnsResults.length === 0) loadNetwork();
            }}
          >
            <Globe size={19} /> 网络与 Wi-Fi
          </button>
          <button
            className={`nav-item ${view === "apps" ? "active" : ""}`}
            onClick={() => {
              setView("apps");
              loadAppsTab(appsTab);
            }}
          >
            <Download size={19} /> 软件与系统项
          </button>
          <button className={`nav-item ${view === "history" ? "active" : ""}`} onClick={() => setView("history")}>
            <History size={19} /> 历史与回滚
            {activeTxCount > 0 && <span className="badge">{activeTxCount}</span>}
          </button>
          <button className={`nav-item ${view === "settings" ? "active" : ""}`} onClick={() => setView("settings")}>
            <Settings size={19} /> 日志与设置
          </button>

          <div className="spacer" />
          <div className="engine-mini">
            <div className="em-top">
              <span className="dot" />
              事务引擎运行中
            </div>
            <p>
              账本已落盘 · 原值实时捕获
              <br />
              所有可逆项支持一键还原
            </p>
          </div>
        </nav>

        {/* 主内容区 */}
        <main className="main">
          <div className="view-wrap">
            {/* ==================== 1. 概览 ==================== */}
            {view === "overview" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>概览</h1>
                    <div className="sub">
                      {overview
                        ? `${overview.hostName} · ${overview.osName} ${overview.osVersion} · 已运行 ${formatUptime(overview.uptimeSeconds)}`
                        : "正在采样系统状态..."}
                    </div>
                  </div>
                  <div className="actions">
                    <button
                      className="btn tonal"
                      disabled={busy}
                      onClick={async () => {
                        setBusy(true);
                        try {
                          setHwDetails(await api.getHardwareDetails());
                          showSnack("已读取主板、内存与电池健康详情");
                        } catch (e) {
                          showSnack(String(e));
                        } finally {
                          setBusy(false);
                        }
                      }}
                    >
                      <Cpu size={16} /> 硬件与电池报告
                    </button>
                    <button
                      className="btn filled"
                      disabled={busy}
                      onClick={async () => {
                        setBusy(true);
                        try {
                          showSnack(await api.createRestorePoint("BaiTweak 手动还原点"));
                        } catch (e) {
                          showSnack(String(e));
                        } finally {
                          setBusy(false);
                        }
                      }}
                    >
                      <Save size={16} /> 创建还原点
                    </button>
                  </div>
                </div>

                <div className="hero">
                  <div className="hero-ic">
                    <ShieldCheck size={34} />
                  </div>
                  <div>
                    <h2>
                      {stats.drifted > 0
                        ? `检测到 ${stats.drifted} 项优化被系统更新重置`
                        : "系统状态良好，全部改动可逆"}
                    </h2>
                    <p>
                      每次 Apply 前先捕获原值并写入本地事务账本，写入后自动读回核对。你可以按单项、按预设随时精确还原，也可以一键导出 JSON 给重装后或朋友使用。
                    </p>
                    <div className="chips">
                      <span className="chip">
                        <Check size={14} /> 已生效 {stats.applied} 项
                      </span>
                      <span className="chip">
                        <Layers size={14} /> 账本记录 {journal?.entries.length ?? 0} 条
                      </span>
                      <span className="chip">
                        <Undo2 size={14} /> {activeTxCount} 项待还原可随时回滚
                      </span>
                    </div>
                  </div>
                </div>

                <div className="stat-grid">
                  <div className="stat c1">
                    <div className="s-ic"><Cpu size={19} /></div>
                    <div className="s-label">处理器负载</div>
                    <div className="s-value">{overview ? `${overview.cpuUsage}%` : "—"}</div>
                    <div className="s-note">{overview ? `${overview.cpuBrand}\n${overview.cpuCores} 线程` : "读取中"}</div>
                  </div>
                  <div className="stat c2">
                    <div className="s-ic"><HardDrive size={19} /></div>
                    <div className="s-label">内存占用</div>
                    <div className="s-value">{overview ? `${overview.memoryUsage}%` : "—"}</div>
                    <div className="s-note">
                      {overview ? `已用 ${overview.memoryUsedGb} GB\n共 ${overview.memoryTotalGb} GB` : "读取中"}
                    </div>
                  </div>
                  <div className="stat c3">
                    <div className="s-ic"><History size={19} /></div>
                    <div className="s-label">未还原变更</div>
                    <div className="s-value">{activeTxCount} 项</div>
                    <div className="s-note">全部记录了原始值<br />可逐项或整批回滚</div>
                  </div>
                  <div className={`stat c4 ${stats.drifted === 0 ? "ok" : ""}`}>
                    <div className="s-ic"><ShieldCheck size={19} /></div>
                    <div className="s-label">更新漂移检测</div>
                    <div className="s-value">{stats.drifted} 项</div>
                    <div className="s-note">
                      {stats.drifted > 0 ? "点击优化页筛选查看\n可一键重新应用" : "当前配置无漂移\n系统状态与账本一致"}
                    </div>
                  </div>
                </div>

                {hwDetails && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>硬件与电池健康详情</h3>
                    <div className="c-sub">
                      主板：{hwDetails.motherboard} ｜ BIOS：{hwDetails.bios}
                      <br />
                      显卡：{hwDetails.gpus.join(" / ") || "无"}
                      <br />
                      内存条：{hwDetails.memoryModules.join(" + ") || "无"}
                      <br />
                      {hwDetails.battery
                        ? `电池（${hwDetails.battery.name}）：电量 ${hwDetails.battery.chargePercent}% · 健康度 ${hwDetails.battery.healthPercent}%（满充 ${hwDetails.battery.fullChargedMwh} / 设计 ${hwDetails.battery.designCapacityMwh} mWh）`
                        : "电池：未检测到电池（台式机）"}
                    </div>
                  </div>
                )}

                <div className="grid-2-asym">
                  <div className="card">
                    <h3>模块状态分布</h3>
                    <div className="c-sub">{stats.total} 个模块 · 12 个分类</div>
                    <div className="donut-wrap">
                      <div className="donut">
                        <svg width="132" height="132" viewBox="0 0 132 132">
                          <circle cx="66" cy="66" r="54" fill="none" stroke="var(--surface-high)" strokeWidth="16" />
                          <circle
                            cx="66"
                            cy="66"
                            r="54"
                            fill="none"
                            stroke="var(--primary)"
                            strokeWidth="16"
                            strokeDasharray={`${appliedArc} ${circ}`}
                            strokeLinecap="round"
                          />
                          <circle
                            cx="66"
                            cy="66"
                            r="54"
                            fill="none"
                            stroke="var(--tertiary-container)"
                            strokeWidth="16"
                            strokeDasharray={`${notAppliedArc} ${circ}`}
                            strokeDashoffset={-appliedArc - 4}
                          />
                        </svg>
                        <div className="d-center">
                          <div className="d-num">{stats.applied}</div>
                          <div className="d-cap">已应用</div>
                        </div>
                      </div>
                      <div className="legend">
                        <div className="li"><span className="sw" style={{ background: "var(--primary)" }} />已应用<span className="n">{stats.applied}</span></div>
                        <div className="li"><span className="sw" style={{ background: "var(--tertiary-container)" }} />未应用/部分<span className="n">{stats.notApplied}</span></div>
                        <div className="li"><span className="sw" style={{ background: "var(--outline-variant)" }} />动作/未知<span className="n">{stats.unknown}</span></div>
                        <div className="li"><span className="sw" style={{ background: "#ba1a1a" }} />更新漂移<span className="n">{stats.drifted}</span></div>
                      </div>
                    </div>
                  </div>

                  <div className="card">
                    <h3>
                      预设快捷入口
                      <button className="btn text more" onClick={() => setView("presets")}>
                        全部 {profiles.length} 个 <ArrowRight size={15} />
                      </button>
                    </h3>
                    <div className="c-sub">选中一个预设一键应用，整批可撤销</div>
                    <div className="preset-grid">
                      {profiles.slice(0, 4).map((p, idx) => (
                        <button
                          key={p.id}
                          className={`preset p${(idx % 4) + 1}`}
                          disabled={busy}
                          onClick={async () => {
                            setBusy(true);
                            try {
                              const res = await api.applyModulesBatch(p.modules);
                              showSnack(`预设「${p.name}」已应用 ${res.length} 项`);
                              await refreshCore();
                            } catch (e) {
                              showSnack(String(e));
                            } finally {
                              setBusy(false);
                            }
                          }}
                        >
                          <div className="p-name">{p.name}</div>
                          <div className="p-desc">{p.desc}</div>
                          <div className="p-meta">{p.modules.length} 个模块 · 点击应用</div>
                        </button>
                      ))}
                    </div>
                  </div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3>
                    最近事务
                    <button className="btn text more" onClick={() => setView("history")}>
                      查看全部 <ArrowRight size={15} />
                    </button>
                  </h3>
                  <div className="tx-list">
                    {(journal?.entries ?? []).slice(0, 5).map((e) => (
                      <div className="tx" key={e.id}>
                        <div className="tx-ic"><History size={18} /></div>
                        <div className="tx-main">
                          <div className="tx-name">{e.moduleName} <span className="mono" style={{ opacity: 0.65 }}>{e.moduleId}</span></div>
                          <div className="tx-meta">{e.timestamp} · {e.action} · 共 {e.operations.length} 项操作</div>
                        </div>
                        <span className={`status ${e.status === "applied" ? "done" : e.status === "reverted" ? "rolled" : "warn"}`}>
                          {e.status === "applied" ? "已应用" : e.status === "reverted" ? "已还原" : e.status}
                        </span>
                      </div>
                    ))}
                    {(!journal || journal.entries.length === 0) && (
                      <div className="c-sub" style={{ paddingTop: 10 }}>暂无事务记录。</div>
                    )}
                  </div>
                </div>
              </>
            )}

            {/* ==================== 2. 优化与自定义 ==================== */}
            {view === "modules" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>优化与自定义</h1>
                    <div className="sub">拨动开关加入右下角待应用清单，也可直接单项应用或回滚 —— 每项写入前先记原值</div>
                  </div>
                  <div className="actions">
                    <button
                      className="btn tonal"
                      disabled={busy}
                      onClick={async () => {
                        try { showSnack(await api.restartExplorer()); } catch (e) { showSnack(String(e)); }
                      }}
                    >
                      重启资源管理器
                    </button>
                  </div>
                </div>

                <div className="search-bar">
                  <Search size={18} />
                  <input
                    placeholder={`搜索 ${stats.total} 个模块，如「右键菜单」「遥测」「Copilot」「驱动」`}
                    value={search}
                    onChange={(e) => setSearch(e.target.value)}
                  />
                </div>

                <div className="filter-row">
                  {[
                    ["ALL", `全部 (${stats.total})`],
                    ["OPTIMIZE", "系统优化"],
                    ["CUSTOMIZE", "外观与自定义"],
                    ["REG", "隐私/注册表"],
                    ["AI", "AI / Copilot"],
                    ["UI", "界面外观"],
                    ["GAM", "游戏显卡"],
                    ["PWR", "电源硬件"],
                    ["SVC", "系统服务"],
                    ["SYS", "系统功能"],
                    ["DRIFT", `更新漂移 (${stats.drifted})`],
                  ].map(([k, label]) => (
                    <button
                      key={k}
                      className={`f-chip ${filterKey === k ? "active" : ""}`}
                      onClick={() => setFilterKey(k)}
                    >
                      {filterKey === k && <Check size={14} />}
                      {label}
                    </button>
                  ))}
                </div>

                <div className="module-list">
                  {filteredModules.map((m) => {
                    const st = statuses[m.id]?.status ?? "unknown";
                    const queued = pendingQueue.includes(m.id);
                    const activeEntry = journal?.entries.find(
                      (e) => e.moduleId === m.id && e.action === "apply" && e.status === "applied"
                    );
                    const choiceOp = m.ops.find((op) => Array.isArray(op.choices));
                    const choices = (choiceOp?.choices as Array<{ value: number; label: string; hex?: string }>) ?? [];

                    return (
                      <div className="module" key={m.id}>
                        <div className="m-ic"><CategoryIcon category={m.category} /></div>
                        <div className="m-main">
                          <div className="m-name">
                            {m.name}
                            <span className="tag mono">{m.id}</span>
                          </div>
                          <div className="m-desc">{m.desc}</div>
                          <div className="m-meta">
                            <span className={`tag ${st === "applied" ? "safe" : st === "drifted" ? "careful" : ""}`}>
                              {st === "applied" ? "已应用" : st === "drifted" ? "更新漂移" : st === "partial" ? "部分应用" : "未应用"}
                            </span>
                            <span className={`tag ${m.risk === "high" ? "careful" : ""}`}>
                              {m.risk === "high" ? "高风险" : m.risk === "medium" ? "中风险" : "低风险"}
                            </span>
                            {m.needsExplorerRestart && <span className="tag restart">需重启外壳</span>}
                            {choiceOp && choices.length > 0 && (
                              <select
                                className="md3-select"
                                style={{ padding: "4px 10px", fontSize: 12 }}
                                value={choiceSelections[choiceOp.operationId] ?? choices[0].value}
                                onChange={(e) =>
                                  setChoiceSelections((prev) => ({
                                    ...prev,
                                    [choiceOp.operationId]: Number(e.target.value),
                                  }))
                                }
                              >
                                {choices.map((c) => (
                                  <option key={c.value} value={c.value}>
                                    {c.hex ? `${c.hex} (${c.value})` : c.value} - {c.label}
                                  </option>
                                ))}
                              </select>
                            )}
                          </div>
                        </div>

                        <div style={{ display: "flex", alignItems: "center", gap: 10, flexShrink: 0 }}>
                          {m.id === "NET-01" ? (
                            <button className="btn tonal sm" onClick={() => { setView("network"); if (dnsResults.length === 0) loadNetwork(); }}>
                              前往网络页 <ArrowRight size={13} />
                            </button>
                          ) : m.id === "APP-01" || m.id === "APP-02" ? (
                            <button className="btn tonal sm" onClick={() => { setView("apps"); loadAppsTab("uwp"); }}>
                              前往 UWP 页 <ArrowRight size={13} />
                            </button>
                          ) : m.id === "MNT-02" ? (
                            <button className="btn tonal sm" onClick={() => setView("cleaner")}>
                              前往清理维护 <ArrowRight size={13} />
                            </button>
                          ) : m.id === "MNT-04" ? (
                            <button className="btn tonal sm" onClick={() => { setView("apps"); loadAppsTab("startup"); }}>
                              前往启动项 <ArrowRight size={13} />
                            </button>
                          ) : (
                            <>
                              {activeEntry ? (
                                <button className="btn outline sm" disabled={busy} onClick={() => handleRollback(activeEntry.id)}>
                                  <RotateCcw size={13} /> 回滚
                                </button>
                              ) : choiceOp ? (
                                <button className="btn filled sm" disabled={busy} onClick={() => handleApplySingle(m)}>
                                  应用所选
                                </button>
                              ) : null}
                              <Md3Switch checked={queued || st === "applied"} disabled={busy} onChange={() => toggleQueue(m.id)} />
                            </>
                          )}
                        </div>
                      </div>
                    );
                  })}
                </div>
              </>
            )}

            {/* ==================== 3. 配置预设 ==================== */}
            {view === "presets" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>配置预设与迁移</h1>
                    <div className="sub">9 套预设覆盖常见场景 · 支持整批应用、按预设一键撤销，以及 JSON 导入/导出</div>
                  </div>
                  <div className="actions">
                    <button
                      className="btn tonal"
                      disabled={busy}
                      onClick={async () => {
                        setImportJson(await api.exportActiveProfile("我的 BaiTweak 方案"));
                        showSnack("已导出当前已应用配置到下方 JSON 框");
                      }}
                    >
                      导出当前配置 JSON
                    </button>
                  </div>
                </div>

                <div className="preset-grid all">
                  {profiles.map((p, idx) => (
                    <div className={`preset p${(idx % 4) + 1}`} key={p.id}>
                      <div className="p-name">{p.name}</div>
                      <div className="p-desc">{p.desc}</div>
                      <div className="p-meta mono">{p.modules.length} 项 · {p.modules.slice(0, 4).join(", ")}{p.modules.length > 4 ? "…" : ""}</div>
                      <div style={{ display: "flex", gap: 8, marginTop: 10 }}>
                        <button
                          className="btn filled sm"
                          disabled={busy}
                          onClick={async () => {
                            setBusy(true);
                            try {
                              const list = await api.applyModulesBatch(p.modules);
                              showSnack(`预设「${p.name}」已应用 ${list.length} 项`);
                              await refreshCore();
                            } catch (e) { showSnack(String(e)); }
                            finally { setBusy(false); }
                          }}
                        >
                          一键应用
                        </button>
                        <button
                          className="btn outline sm"
                          disabled={busy}
                          onClick={async () => {
                            setBusy(true);
                            try {
                              const list = await api.rollbackProfile(p.modules);
                              showSnack(`已撤销预设「${p.name}」下 ${list.length} 条记录`);
                              await refreshCore();
                            } catch (e) { showSnack(String(e)); }
                            finally { setBusy(false); }
                          }}
                        >
                          撤销预设
                        </button>
                      </div>
                    </div>
                  ))}
                </div>

                <div className="card" style={{ marginTop: 16 }}>
                  <h3>
                    导入 / 导出 JSON 配置方案
                    <button
                      className="btn filled sm more"
                      disabled={busy || !importJson.trim()}
                      onClick={async () => {
                        setBusy(true);
                        try {
                          const list = await api.importProfileJson(importJson);
                          showSnack(`导入方案完成，共执行 ${list.length} 项模块`);
                          await refreshCore();
                        } catch (e) { showSnack(String(e)); }
                        finally { setBusy(false); }
                      }}
                    >
                      导入并应用
                    </button>
                  </h3>
                  <textarea
                    className="md3-textarea mono"
                    rows={6}
                    style={{ width: "100%", marginTop: 12 }}
                    placeholder="点击右上角「导出当前配置 JSON」或在此粘贴配置 JSON..."
                    value={importJson}
                    onChange={(e) => setImportJson(e.target.value)}
                  />
                </div>
              </>
            )}

            {/* ==================== 4. 清理与磁盘 ==================== */}
            {view === "cleaner" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>清理与磁盘分析</h1>
                    <div className="sub">8 类系统与着色器垃圾扫描清理、常用修复命令，以及 Rust 多线程大文件分析</div>
                  </div>
                  <div className="actions">
                    <button className="btn tonal" disabled={busy} onClick={handleScanJunk}>重新扫描垃圾</button>
                    <button
                      className="btn filled"
                      disabled={busy || selectedJunk.length === 0}
                      onClick={async () => {
                        setBusy(true);
                        try {
                          const res = await api.executeClean(selectedJunk);
                          showSnack(`清理完成：释放 ${formatBytes(res.freedBytes)}（删 ${res.deletedFiles} 个）`);
                          await handleScanJunk();
                        } finally { setBusy(false); }
                      }}
                    >
                      清理已选 ({selectedJunk.length})
                    </button>
                  </div>
                </div>

                <div className="card">
                  <h3>可清理垃圾与缓存</h3>
                  <div className="tx-list">
                    {junkList.map((item) => (
                      <div className="tx" key={item.id}>
                        <input
                          type="checkbox"
                          checked={selectedJunk.includes(item.id)}
                          onChange={(e) =>
                            setSelectedJunk((prev) =>
                              e.target.checked ? [...prev, item.id] : prev.filter((x) => x !== item.id)
                            )
                          }
                        />
                        <div className="tx-main">
                          <div className="tx-name">{item.name}</div>
                          <div className="tx-meta">{item.desc} · <span className="mono">{item.pathHint}</span></div>
                        </div>
                        <span className="status done mono">{formatBytes(item.sizeBytes)} ({item.fileCount})</span>
                      </div>
                    ))}
                  </div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3>快捷系统维护工具</h3>
                  <div className="filter-row" style={{ marginTop: 12 }}>
                    {[
                      ["empty_recycle_bin", "清空回收站"],
                      ["rebuild_icon_cache", "重建图标缓存"],
                      ["flush_dns", "刷新 DNS 缓存"],
                      ["reset_winsock", "重置 Winsock"],
                      ["sfc_verify", "SFC 只读校验"],
                      ["dism_scan", "DISM 健康扫描"],
                      ["hibernate_off", "关闭休眠释 C 盘"],
                      ["hibernate_on", "开启休眠"],
                    ].map(([act, label]) => (
                      <button
                        key={act}
                        className="btn tonal sm"
                        disabled={busy}
                        onClick={async () => {
                          setBusy(true);
                          try {
                            const out = await api.runMaintenance(act);
                            showSnack(`${label} 完成`);
                            setLogs((p) => `${out}\n\n${p}`.slice(0, 8000));
                          } catch (e) { showSnack(String(e)); }
                          finally { setBusy(false); }
                        }}
                      >
                        {label}
                      </button>
                    ))}
                  </div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3>
                    Rust 并发磁盘大文件分析
                    <div className="more" style={{ display: "flex", gap: 8 }}>
                      <input className="md3-input mono" style={{ width: 130 }} value={diskRoot} onChange={(e) => setDiskRoot(e.target.value)} />
                      <input className="md3-input mono" type="number" style={{ width: 84 }} value={diskMinMb} onChange={(e) => setDiskMinMb(Number(e.target.value))} title="大文件阈值 MB" />
                      <button
                        className="btn filled sm"
                        disabled={busy}
                        onClick={async () => {
                          setBusy(true);
                          try {
                            const res = await api.analyzeDisk(diskRoot, diskMinMb);
                            setDiskResult(res);
                            showSnack(`扫描完成：共统计 ${formatBytes(res.totalScannedBytes)}`);
                          } catch (e) { showSnack(String(e)); }
                          finally { setBusy(false); }
                        }}
                      >
                        开始扫盘
                      </button>
                    </div>
                  </h3>
                  {diskResult && (
                    <div className="grid-2">
                      <div>
                        <div className="c-sub" style={{ fontWeight: 700, marginBottom: 6 }}>Top 占用目录</div>
                        {diskResult.topDirs.slice(0, 12).map((d) => (
                          <div className="tx" key={d.path}>
                            <div className="tx-main">
                              <div className="tx-name">{d.name}</div>
                              <div className="tx-meta mono">{d.path}</div>
                            </div>
                            <span className="status done mono">{formatBytes(d.sizeBytes)}</span>
                          </div>
                        ))}
                      </div>
                      <div>
                        <div className="c-sub" style={{ fontWeight: 700, marginBottom: 6 }}>大文件 (≥ {diskMinMb} MB)</div>
                        {diskResult.topFiles.slice(0, 12).map((f) => (
                          <div className="tx" key={f.path}>
                            <div className="tx-main">
                              <div className="tx-name">{f.name}</div>
                              <div className="tx-meta mono">{f.path}</div>
                            </div>
                            <span className="status warn mono">{formatBytes(f.sizeBytes)}</span>
                          </div>
                        ))}
                      </div>
                    </div>
                  )}
                </div>
              </>
            )}

            {/* ==================== 5. 网络与 Wi-Fi ==================== */}
            {view === "network" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>网络、DNS 测速与 Wi-Fi</h1>
                    <div className="sub">异步并发测速 DNS、切换网卡 DNS / DHCP、提取 Wi-Fi 密码与编辑 Hosts</div>
                  </div>
                  <div className="actions">
                    <select className="md3-select" value={selectedAdapter} onChange={(e) => setSelectedAdapter(e.target.value)}>
                      {adapters.map((a) => (
                        <option key={a.name} value={a.name}>{a.name} ({a.status})</option>
                      ))}
                    </select>
                    <button className="btn tonal" disabled={busy} onClick={loadNetwork}>重新测速</button>
                    <button
                      className="btn filled"
                      disabled={busy}
                      onClick={async () => {
                        setBusy(true);
                        try {
                          setWifiList(await api.listWifiPasswords());
                          showSnack("已读取本机全部已保存 Wi-Fi 密码");
                        } catch (e) { showSnack(String(e)); }
                        finally { setBusy(false); }
                      }}
                    >
                      查看 Wi-Fi 密码
                    </button>
                  </div>
                </div>

                <div className="grid-2" style={{ marginTop: 0 }}>
                  {dnsResults.map((d) => (
                    <div className="module" key={d.primary}>
                      <div className="m-main">
                        <div className="m-name">{d.name}</div>
                        <div className="m-desc mono">{d.primary} / {d.secondary}</div>
                      </div>
                      <span className={`status ${d.reachable ? "done" : "warn"} mono`}>
                        {d.latencyMs !== undefined ? `${d.latencyMs} ms` : "超时"}
                      </span>
                      <button
                        className="btn filled sm"
                        disabled={busy || !selectedAdapter}
                        onClick={async () => {
                          try { showSnack(await api.setDns(selectedAdapter, d.primary, d.secondary)); }
                          catch (e) { showSnack(String(e)); }
                        }}
                      >
                        应用
                      </button>
                    </div>
                  ))}
                </div>

                {wifiList.length > 0 && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>已保存的 Wi-Fi 密码 ({wifiList.length})</h3>
                    <div className="grid-2">
                      {wifiList.map((w) => (
                        <div className="tx" key={w.ssid}>
                          <div className="tx-main">
                            <div className="tx-name">{w.ssid}</div>
                            <div className="tx-meta">{w.auth}</div>
                          </div>
                          <span className="status done mono">{w.password}</span>
                        </div>
                      ))}
                    </div>
                  </div>
                )}

                <div className="card" style={{ marginTop: 14 }}>
                  <h3>
                    Hosts 文件编辑（保存前自动备份）
                    <div className="more" style={{ display: "flex", gap: 8 }}>
                      <button
                        className="btn outline sm"
                        disabled={busy || !selectedAdapter}
                        onClick={async () => {
                          try { showSnack(await api.setDns(selectedAdapter, "dhcp")); }
                          catch (e) { showSnack(String(e)); }
                        }}
                      >
                        恢复 DHCP DNS
                      </button>
                      <button
                        className="btn filled sm"
                        disabled={busy}
                        onClick={async () => {
                          try { showSnack(await api.saveHosts(hostsText)); }
                          catch (e) { showSnack(String(e)); }
                        }}
                      >
                        保存 Hosts
                      </button>
                    </div>
                  </h3>
                  <textarea
                    className="md3-textarea mono"
                    rows={7}
                    style={{ width: "100%", marginTop: 12 }}
                    value={hostsText}
                    onChange={(e) => setHostsText(e.target.value)}
                  />
                </div>
              </>
            )}

            {/* ==================== 6. 软件与系统项 ==================== */}
            {view === "apps" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>软件与系统项管理</h1>
                    <div className="sub">WinGet 装机/升级、已装软件卸载、UWP 白名单卸载、开机启动项、右键菜单与文件解锁</div>
                  </div>
                  <input className="md3-input" placeholder="筛选名称..." value={appSearch} onChange={(e) => setAppSearch(e.target.value)} />
                </div>

                <div className="filter-row">
                  {(
                    [
                      ["winget", "WinGet 装机"],
                      ["installed", "已安装软件"],
                      ["uwp", "预装 UWP"],
                      ["startup", "开机启动项"],
                      ["context", "右键菜单管理"],
                      ["lock", "文件占用解锁"],
                    ] as [AppsSubTab, string][]
                  ).map(([k, label]) => (
                    <button key={k} className={`f-chip ${appsTab === k ? "active" : ""}`} onClick={() => loadAppsTab(k)}>
                      {appsTab === k && <Check size={14} />}
                      {label}
                    </button>
                  ))}
                </div>

                {appsTab === "winget" && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>
                      WinGet 常用装机软件
                      <button
                        className="btn filled sm more"
                        disabled={busy}
                        onClick={async () => {
                          setBusy(true);
                          try {
                            const out = await api.upgradeAllWinget();
                            setLogs((p) => `${out}\n\n${p}`.slice(0, 8000));
                            showSnack("WinGet 全部软件升级完成");
                          } catch (e) { showSnack(String(e)); }
                          finally { setBusy(false); }
                        }}
                      >
                        一键升级全部软件
                      </button>
                    </h3>
                    <div className="grid-2">
                      {wingetPkgs.map((p) => (
                        <div className="tx" key={p.id}>
                          <div className="tx-main">
                            <div className="tx-name">{p.name} <span className="tag">{p.category}</span></div>
                            <div className="tx-meta">{p.desc} · <span className="mono">{p.id}</span></div>
                          </div>
                          <button
                            className="btn tonal sm"
                            disabled={busy}
                            onClick={async () => {
                              setBusy(true);
                              try { showSnack(await api.installWingetPackage(p.id)); }
                              catch (e) { showSnack(String(e)); }
                              finally { setBusy(false); }
                            }}
                          >
                            安装
                          </button>
                        </div>
                      ))}
                    </div>
                  </div>
                )}

                {appsTab === "installed" && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>已安装软件 ({installedApps.length})</h3>
                    <div className="tx-list">
                      {installedApps
                        .filter((a) => !appSearch || a.name.toLowerCase().includes(appSearch.toLowerCase()))
                        .map((a) => (
                          <div className="tx" key={`${a.scope}:${a.name}`}>
                            <div className="tx-main">
                              <div className="tx-name">{a.name} <span className="tag">{a.version || "-"}</span></div>
                              <div className="tx-meta">{a.publisher || "未知发布者"}</div>
                            </div>
                            <button
                              className="btn danger sm"
                              disabled={busy}
                              onClick={async () => {
                                setBusy(true);
                                try {
                                  showSnack(await api.uninstallSoftware(a.uninstallString));
                                  await loadAppsTab("installed");
                                } catch (e) { showSnack(String(e)); }
                                finally { setBusy(false); }
                              }}
                            >
                              卸载
                            </button>
                          </div>
                        ))}
                    </div>
                  </div>
                )}

                {appsTab === "uwp" && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>可移除 UWP 应用（已排除核心系统组件白名单）</h3>
                    <div className="tx-list">
                      {uwpApps
                        .filter((a) => !appSearch || a.name.toLowerCase().includes(appSearch.toLowerCase()))
                        .map((a) => (
                          <div className="tx" key={a.packageFullName}>
                            <div className="tx-main">
                              <div className="tx-name">{a.name}</div>
                              <div className="tx-meta mono">{a.packageFullName}</div>
                            </div>
                            <button
                              className="btn danger sm"
                              disabled={busy}
                              onClick={async () => {
                                setBusy(true);
                                try {
                                  showSnack(await api.removeUwpApp(a.packageFullName));
                                  await loadAppsTab("uwp");
                                } catch (e) { showSnack(String(e)); }
                                finally { setBusy(false); }
                              }}
                            >
                              卸载
                            </button>
                          </div>
                        ))}
                    </div>
                  </div>
                )}

                {appsTab === "startup" && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>开机启动项（禁用自动备份，随时可恢复）</h3>
                    <div className="tx-list">
                      {startups.map((s) => (
                        <div className="tx" key={s.id}>
                          <div className="tx-main">
                            <div className="tx-name">{s.name} <span className="tag">{s.scope}</span></div>
                            <div className="tx-meta mono">{s.command}</div>
                          </div>
                          <Md3Switch
                            checked={s.enabled}
                            disabled={busy}
                            onChange={async () => {
                              try {
                                showSnack(await api.toggleStartup(s.scope, s.name, !s.enabled));
                                await loadAppsTab("startup");
                              } catch (e) { showSnack(String(e)); }
                            }}
                          />
                        </div>
                      ))}
                    </div>
                  </div>
                )}

                {appsTab === "context" && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>第三方右键菜单管理（LegacyDisable 无损隐藏）</h3>
                    <div className="tx-list">
                      {contextMenus
                        .filter((c) => !appSearch || c.label.toLowerCase().includes(appSearch.toLowerCase()) || c.name.toLowerCase().includes(appSearch.toLowerCase()))
                        .map((c) => (
                          <div className="tx" key={c.id}>
                            <div className="tx-main">
                              <div className="tx-name">{c.label} <span className="tag">{c.scope}</span></div>
                              <div className="tx-meta mono">{c.regPath}</div>
                            </div>
                            <Md3Switch
                              checked={c.enabled}
                              disabled={busy}
                              onChange={async () => {
                                try {
                                  showSnack(await api.toggleContextMenu(c.regPath, !c.enabled));
                                  await loadAppsTab("context");
                                } catch (e) { showSnack(String(e)); }
                              }}
                            />
                          </div>
                        ))}
                    </div>
                  </div>
                )}

                {appsTab === "lock" && (
                  <div className="card" style={{ marginTop: 14 }}>
                    <h3>文件占用检测与解锁（Restart Manager）</h3>
                    <div style={{ display: "flex", gap: 10, marginTop: 12 }}>
                      <input
                        className="md3-input mono"
                        style={{ flex: 1 }}
                        placeholder="输入被占用的完整文件路径，如 D:\test.zip"
                        value={lockPath}
                        onChange={(e) => setLockPath(e.target.value)}
                      />
                      <button
                        className="btn filled"
                        disabled={busy || !lockPath.trim()}
                        onClick={async () => {
                          setBusy(true);
                          try {
                            const res = await api.findFileLocks(lockPath.trim());
                            setLockProcs(res);
                            showSnack(res.length ? `找到 ${res.length} 个占用进程` : "未检测到进程占用该文件");
                          } catch (e) { showSnack(String(e)); }
                          finally { setBusy(false); }
                        }}
                      >
                        检测占用
                      </button>
                    </div>
                    <div className="tx-list">
                      {lockProcs.map((p) => (
                        <div className="tx" key={p.pid}>
                          <div className="tx-main">
                            <div className="tx-name">{p.name} <span className="tag mono">PID {p.pid}</span></div>
                            <div className="tx-meta mono">{p.path}</div>
                          </div>
                          <button
                            className="btn danger sm"
                            disabled={busy}
                            onClick={async () => {
                              try {
                                showSnack(await api.killProcess(p.pid));
                                setLockProcs((prev) => prev.filter((x) => x.pid !== p.pid));
                              } catch (e) { showSnack(String(e)); }
                            }}
                          >
                            结束进程
                          </button>
                        </div>
                      ))}
                    </div>
                  </div>
                )}
              </>
            )}

            {/* ==================== 7. 历史与回滚 ==================== */}
            {view === "history" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>历史与回滚</h1>
                    <div className="sub">事务账本逐操作落盘 · 随时可按事务精确还原系统原始值</div>
                  </div>
                  <div className="actions">
                    <button
                      className="btn outline"
                      disabled={busy}
                      onClick={async () => {
                        const n = await api.pruneJournal();
                        showSnack(`已清理 ${n} 条已还原/无需回滚的旧记录`);
                        await refreshCore();
                      }}
                    >
                      清理已还原记录
                    </button>
                  </div>
                </div>

                <div className="card">
                  <h3>全部事务 ({journal?.entries.length ?? 0})</h3>
                  <div className="tx-list">
                    {(journal?.entries ?? []).map((e) => (
                      <div className="tx" key={e.id}>
                        <div className="tx-ic"><History size={18} /></div>
                        <div className="tx-main">
                          <div className="tx-name">{e.moduleName} <span className="tag mono">{e.moduleId}</span></div>
                          <div className="tx-meta">{e.timestamp} · {e.action} · 共 {e.operations.length} 项操作</div>
                        </div>
                        <span className={`status ${e.status === "applied" ? "done" : e.status === "reverted" ? "rolled" : "warn"}`}>
                          {e.status === "applied" ? "已应用" : e.status === "reverted" ? "已还原" : e.status}
                        </span>
                        {e.action === "apply" && e.status === "applied" && (
                          <button className="btn outline sm" disabled={busy} onClick={() => handleRollback(e.id)}>
                            <RotateCcw size={13} /> 回滚
                          </button>
                        )}
                      </div>
                    ))}
                    {(!journal || journal.entries.length === 0) && (
                      <div className="c-sub" style={{ paddingTop: 10 }}>暂无事务记录。</div>
                    )}
                  </div>
                </div>
              </>
            )}

            {/* ==================== 8. 日志与设置 ==================== */}
            {view === "settings" && (
              <>
                <div className="page-head">
                  <div>
                    <h1>日志与设置</h1>
                    <div className="sub">外观动态取色、安全执行偏好、本地存储目录与引擎实时日志</div>
                  </div>
                  <div className="actions">
                    <button
                      className="btn outline"
                      onClick={() => {
                        setHue(262);
                        setCustomSeedText("");
                        setIsDark(false);
                        setAutoRestorePoint(false);
                        setConfirmHighRisk(true);
                        setPromptExplorer(true);
                        showSnack("已恢复全部默认主题与偏好设置");
                      }}
                    >
                      恢复默认设置
                    </button>
                  </div>
                </div>

                <div className="card">
                  <h3><Palette size={18} /> 外观与动态主题色（当前：种子色 · {seedLabel}）</h3>
                  <div style={{ display: "flex", alignItems: "center", gap: 12, marginTop: 14, flexWrap: "wrap" }}>
                    {SEED_PRESETS.map((s) => (
                      <button
                        key={s.name}
                        className={`seed-dot ${hue === s.hue ? "active" : ""}`}
                        style={{ background: s.swatch }}
                        title={s.name}
                        onClick={() => {
                          setHue(s.hue);
                          setCustomSeedText("");
                        }}
                      />
                    ))}
                    <label className="seed-custom" title="自选任意颜色">
                      <input
                        type="color"
                        onChange={(e) => {
                          setHue(hexToHue(e.target.value));
                          setCustomSeedText(`自选 ${e.target.value.toUpperCase()}`);
                        }}
                      />
                    </label>
                    <div style={{ marginLeft: "auto", display: "flex", alignItems: "center", gap: 10 }}>
                      <span className="c-sub" style={{ margin: 0 }}>深色模式</span>
                      <Md3Switch checked={isDark} onChange={() => setIsDark((d) => !d)} />
                    </div>
                  </div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3><ShieldCheck size={18} /> 安全与执行偏好</h3>
                  <div className="tx-list">
                    <div className="tx">
                      <div className="tx-main">
                        <div className="tx-name">批量应用前自动尝试创建系统还原点</div>
                        <div className="tx-meta">若系统保护未开启会自动跳过，不阻塞正常应用</div>
                      </div>
                      <Md3Switch checked={autoRestorePoint} onChange={() => setAutoRestorePoint((v) => !v)} />
                    </div>
                    <div className="tx">
                      <div className="tx-main">
                        <div className="tx-name">高风险模块应用前二次确认</div>
                        <div className="tx-meta">批量提交包含高风险模块时弹出确认提示，防误操作</div>
                      </div>
                      <Md3Switch checked={confirmHighRisk} onChange={() => setConfirmHighRisk((v) => !v)} />
                    </div>
                    <div className="tx">
                      <div className="tx-main">
                        <div className="tx-name">外观类修改后提示重启资源管理器</div>
                        <div className="tx-meta">修改任务栏、右键菜单、扩展名等项后提醒重启外壳立即生效</div>
                      </div>
                      <Md3Switch checked={promptExplorer} onChange={() => setPromptExplorer((v) => !v)} />
                    </div>
                  </div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3><FolderOpen size={18} /> 本地存储与目录管理</h3>
                  <div className="tx-list">
                    <div className="tx">
                      <div className="tx-main">
                        <div className="tx-name">
                          运行模式：{appPaths?.isPortable ? "绿色便携模式" : "标准模式"}
                        </div>
                        <div className="tx-meta mono">配置目录：{appPaths?.configDir || "—"}</div>
                      </div>
                      <button
                        className="btn tonal sm"
                        disabled={!appPaths?.configDir}
                        onClick={() => appPaths && api.openFolder(appPaths.configDir).catch((e) => showSnack(String(e)))}
                      >
                        打开配置目录
                      </button>
                    </div>
                    <div className="tx">
                      <div className="tx-main">
                        <div className="tx-name">事务回滚账本</div>
                        <div className="tx-meta mono">{appPaths?.journalFile || "—"}</div>
                      </div>
                      <div style={{ display: "flex", gap: 8 }}>
                        <button
                          className="btn tonal sm"
                          disabled={!appPaths?.stateDir}
                          onClick={() => appPaths && api.openFolder(appPaths.stateDir).catch((e) => showSnack(String(e)))}
                        >
                          打开账本目录
                        </button>
                        <button
                          className="btn outline sm"
                          disabled={busy}
                          onClick={async () => {
                            const n = await api.pruneJournal();
                            showSnack(`已清理 ${n} 条已还原旧记录`);
                            await refreshCore();
                          }}
                        >
                          瘦身账本
                        </button>
                      </div>
                    </div>
                  </div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3>
                    引擎实时日志
                    <div className="more" style={{ display: "flex", gap: 8 }}>
                      <button
                        className="btn tonal sm"
                        onClick={() => {
                          navigator.clipboard?.writeText(logs);
                          showSnack("日志已复制到剪贴板");
                        }}
                      >
                        <Copy size={13} /> 复制日志
                      </button>
                      <button className="btn outline sm" onClick={() => setLogs("")}>
                        清空日志
                      </button>
                    </div>
                  </h3>
                  <div className="log-box">{logs || "（当前无日志输出）"}</div>
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3><RefreshCw size={18} /> 版本与检查更新</h3>
                  <div className="c-sub">当前版本：<strong>v0.2.0</strong> · 支持通过 GitHub Releases 检查最新版本</div>
                  <div style={{ display: "flex", gap: 10, marginTop: 12, flexWrap: "wrap", alignItems: "center" }}>
                    <input
                      className="md3-input mono"
                      style={{ flex: 1, minWidth: 240 }}
                      placeholder="填写 GitHub 仓库（格式：用户名/仓库名，如 Bai/BaiTweak）"
                      value={updateRepo}
                      onChange={(e) => setUpdateRepo(e.target.value)}
                    />
                    <button
                      className="btn filled"
                      disabled={checkingUpdate || !updateRepo.trim()}
                      onClick={async () => {
                        setCheckingUpdate(true);
                        try {
                          const res = await api.checkUpdate(updateRepo.trim());
                          setUpdateResult(res);
                          showSnack(
                            res.hasUpdate
                              ? `发现新版本 v${res.latestVersion}（当前 v${res.currentVersion}）`
                              : `当前已是最新版本 v${res.currentVersion}`
                          );
                        } catch (e) {
                          setUpdateResult(null);
                          showSnack(`检查更新失败: ${String(e)}`);
                        } finally {
                          setCheckingUpdate(false);
                        }
                      }}
                    >
                      <RefreshCw size={15} /> {checkingUpdate ? "检查中..." : "立即检查更新"}
                    </button>
                  </div>
                  {updateResult && (
                    <div className="tx" style={{ marginTop: 12, borderBottom: "none", paddingBottom: 0 }}>
                      <div className="tx-main">
                        <div className="tx-name">
                          {updateResult.hasUpdate
                            ? `发现新版本 v${updateResult.latestVersion}`
                            : `当前已是最新版本 v${updateResult.currentVersion}`}
                        </div>
                        <div className="tx-meta">
                          {updateResult.publishedAt ? `发布时间：${updateResult.publishedAt}` : ""}
                          {updateResult.releaseNotes ? ` · ${updateResult.releaseNotes.slice(0, 120)}` : ""}
                        </div>
                      </div>
                      {updateResult.hasUpdate && updateResult.downloadUrl && (
                        <button
                          className="btn tonal sm"
                          onClick={() => api.openUrl(updateResult.downloadUrl).catch((e) => showSnack(String(e)))}
                        >
                          <ExternalLink size={14} /> 前往下载
                        </button>
                      )}
                    </div>
                  )}
                </div>

                <div className="card" style={{ marginTop: 14 }}>
                  <h3>关于 BaiTweak</h3>
                  <div className="c-sub">
                    v0.2.0 · Rust + Tauri 2 + Material Design 3
                    <br />
                    {stats.total} 项可逆调优模块 · {profiles.length} 套预设 · 垃圾清理 / 并发扫盘 / DNS 测速 / Wi-Fi 密码 / 软件卸载 / 右键管理 / 文件解锁。
                  </div>
                </div>
              </>
            )}
          </div>
        </main>
      </div>

      {/* MD3 悬浮应用按钮 FAB */}
      {(pendingQueue.length > 0 || view === "modules") && (
        <button className="fab" disabled={busy} onClick={applyQueuedModules}>
          <Zap size={20} />
          应用变更
          <span className="fab-badge">{pendingQueue.length}</span>
        </button>
      )}

      {/* MD3 底部 Snackbar */}
      {snack && (
        <div className="snackbar">
          <span>{snack}</span>
          <button onClick={() => setSnack("")}>知道了</button>
        </div>
      )}
    </div>
  );
}
