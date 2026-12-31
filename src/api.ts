import { invoke } from "@tauri-apps/api/core";

export interface DiskStat {
  name: string;
  mountPoint: string;
  totalGb: number;
  availableGb: number;
  usedPercent: number;
}

export interface SystemOverview {
  hostName: string;
  osName: string;
  osVersion: string;
  uptimeSeconds: number;
  cpuBrand: string;
  cpuCores: number;
  cpuUsage: number;
  memoryUsedGb: number;
  memoryTotalGb: number;
  memoryUsage: number;
  disks: DiskStat[];
  isAdmin: boolean;
}

export interface CatalogCategory {
  id: string;
  name: string;
  desc: string;
}

export interface CatalogOperation {
  type: string;
  operationId: string;
  [key: string]: unknown;
}

export interface CatalogModule {
  id: string;
  name: string;
  category: string;
  risk: "low" | "medium" | "high";
  nature: string;
  desc: string;
  needConfirm?: boolean;
  needsExplorerRestart?: boolean;
  ops: CatalogOperation[];
}

export interface CatalogDocument {
  schemaVersion: number;
  catalogVersion: string;
  categories: CatalogCategory[];
  settingsGroups: { id: string; name: string; modules: string[] }[];
  modules: CatalogModule[];
}

export interface CatalogProfile {
  id: string;
  name: string;
  desc: string;
  modules: string[];
}

export interface ModuleRuntimeStatus {
  id: string;
  status: "applied" | "partial" | "not_applied" | "unknown" | "drifted";
  journalActive: boolean;
}

export interface OperationRecord {
  operationId: string;
  opType: string;
  target: string;
  ok: boolean;
  skipped: boolean;
  message: string;
  before?: unknown;
  after?: unknown;
}

export interface JournalEntry {
  id: string;
  moduleId: string;
  moduleName: string;
  action: string;
  status: string;
  timestamp: string;
  targetEntryId?: string;
  operations: OperationRecord[];
}

export interface JournalDocument {
  schemaVersion: number;
  updatedAt: string;
  entries: JournalEntry[];
}

export interface CleanCategory {
  id: string;
  name: string;
  desc: string;
  pathHint: string;
  sizeBytes: number;
  fileCount: number;
}

export interface CleanResult {
  freedBytes: number;
  deletedFiles: number;
  skippedFiles: number;
  details: string[];
}

export interface DnsBenchmarkItem {
  name: string;
  primary: string;
  secondary: string;
  latencyMs?: number;
  reachable: boolean;
}

export interface NetworkAdapterInfo {
  name: string;
  status: string;
}

export interface StartupItem {
  id: string;
  name: string;
  command: string;
  scope: string;
  enabled: boolean;
}

export interface WingetPackage {
  id: string;
  name: string;
  category: string;
  desc: string;
}

export interface InstalledSoftware {
  name: string;
  version: string;
  publisher: string;
  uninstallString: string;
  scope: string;
}

export interface UwpAppItem {
  name: string;
  packageFullName: string;
  packageFamilyName: string;
}

export interface DiskEntryItem {
  name: string;
  path: string;
  sizeBytes: number;
  isDir: boolean;
  fileCount: number;
}

export interface DiskAnalysisResult {
  rootPath: string;
  totalScannedBytes: number;
  topDirs: DiskEntryItem[];
  topFiles: DiskEntryItem[];
}

export interface ContextMenuItem {
  id: string;
  scope: string;
  regPath: string;
  name: string;
  label: string;
  enabled: boolean;
}

export interface WifiCredential {
  ssid: string;
  auth: string;
  password: string;
}

export interface BatteryHealth {
  name: string;
  chargePercent: number;
  designCapacityMwh: number;
  fullChargedMwh: number;
  healthPercent: number;
}

export interface HardwareDetails {
  motherboard: string;
  bios: string;
  gpus: string[];
  memoryModules: string[];
  battery?: BatteryHealth;
}

export interface FileLockProcess {
  pid: number;
  name: string;
  path: string;
}

export interface AppPathsInfo {
  configDir: string;
  stateDir: string;
  journalFile: string;
  isPortable: boolean;
}

export interface UpdateCheckResult {
  currentVersion: string;
  latestVersion: string;
  hasUpdate: boolean;
  releaseNotes: string;
  downloadUrl: string;
  publishedAt: string;
}

export const api = {
  getSystemOverview: () => invoke<SystemOverview>("get_system_overview"),
  getCatalog: () => invoke<CatalogDocument>("get_catalog"),
  getProfiles: () => invoke<{ profiles: CatalogProfile[] }>("get_profiles"),
  getModulesStatus: () => invoke<ModuleRuntimeStatus[]>("get_modules_status"),
  applyModule: (moduleId: string, overrides?: Record<string, unknown>) =>
    invoke<JournalEntry>("apply_module", { moduleId, overrides }),
  applyModulesBatch: (moduleIds: string[]) =>
    invoke<JournalEntry[]>("apply_modules_batch", { moduleIds }),
  rollbackProfile: (moduleIds: string[]) =>
    invoke<JournalEntry[]>("rollback_profile", { moduleIds }),
  importProfileJson: (jsonStr: string) =>
    invoke<JournalEntry[]>("import_profile_json", { jsonStr }),
  getJournal: () => invoke<JournalDocument>("get_journal"),
  rollbackTransaction: (entryId: string) =>
    invoke<JournalEntry>("rollback_transaction", { entryId }),
  pruneJournal: () => invoke<number>("prune_journal"),
  exportActiveProfile: (name: string) =>
    invoke<string>("export_active_profile", { name }),
  restartExplorer: () => invoke<string>("restart_explorer"),
  createRestorePoint: (desc: string) =>
    invoke<string>("create_restore_point", { desc }),
  scanJunk: () => invoke<CleanCategory[]>("scan_junk"),
  executeClean: (ids: string[]) => invoke<CleanResult>("execute_clean", { ids }),
  runMaintenance: (action: string) => invoke<string>("run_maintenance", { action }),
  benchmarkDns: () => invoke<DnsBenchmarkItem[]>("benchmark_dns"),
  listAdapters: () => invoke<NetworkAdapterInfo[]>("list_adapters"),
  setDns: (adapter: string, primary: string, secondary?: string) =>
    invoke<string>("set_dns", { adapter, primary, secondary }),
  readHosts: () => invoke<string>("read_hosts"),
  saveHosts: (content: string) => invoke<string>("save_hosts", { content }),
  listStartup: () => invoke<StartupItem[]>("list_startup"),
  toggleStartup: (scope: string, name: string, enable: boolean) =>
    invoke<string>("toggle_startup", { scope, name, enable }),
  listWingetPackages: () => invoke<WingetPackage[]>("list_winget_packages"),
  installWingetPackage: (packageId: string) =>
    invoke<string>("install_winget_package", { packageId }),
  upgradeAllWinget: () => invoke<string>("upgrade_all_winget"),
  listInstalledSoftware: () => invoke<InstalledSoftware[]>("list_installed_software"),
  uninstallSoftware: (uninstallString: string) =>
    invoke<string>("uninstall_software", { uninstallString }),
  listUwpApps: () => invoke<UwpAppItem[]>("list_uwp_apps"),
  removeUwpApp: (packageFullName: string) =>
    invoke<string>("remove_uwp_app", { packageFullName }),
  analyzeDisk: (root: string, minFileMb?: number) =>
    invoke<DiskAnalysisResult>("analyze_disk", { root, minFileMb }),
  listContextMenu: () => invoke<ContextMenuItem[]>("list_context_menu"),
  toggleContextMenu: (regPath: string, enable: boolean) =>
    invoke<string>("toggle_context_menu", { regPath, enable }),
  listWifiPasswords: () => invoke<WifiCredential[]>("list_wifi_passwords"),
  getHardwareDetails: () => invoke<HardwareDetails>("get_hardware_details"),
  findFileLocks: (targetPath: string) =>
    invoke<FileLockProcess[]>("find_file_locks", { targetPath }),
  killProcess: (pid: number) => invoke<string>("kill_process", { pid }),
  getAppPaths: () => invoke<AppPathsInfo>("get_app_paths"),
  openFolder: (path: string) => invoke<string>("open_folder", { path }),
  checkUpdate: (repo: string) => invoke<UpdateCheckResult>("check_update", { repo }),
  openUrl: (url: string) => invoke<string>("open_url", { url }),
};
