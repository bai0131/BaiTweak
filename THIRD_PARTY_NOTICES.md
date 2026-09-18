# 第三方组件与来源声明

本文件记录 BaiWindowsTools 使用或参考的外部项目与运行时组件，供发布前许可审查使用。

## 参考项目（仅参考功能与 Windows 调整方式）

| 项目 | 许可 | 本仓库的使用方式 |
|---|---|---|
| [optimizerDuck](https://github.com/itsfatduck/optimizerDuck) | GPL-3.0 | 仅参考其"Apply 前捕获原始状态、按变更记录精确回滚"的架构思路，以及部分 Windows 注册表/服务/电源调整的公开取值。**未复制其源码、XAML、资源或本地化文件。** |
| [RyTuneX](https://github.com/rayenghanmi/RyTuneX) | AGPL-3.0 | 仅参考部分策略键与目标包清单（如 AI/Recall 相关项）。**未包含其源码、UI、资源、`RemoveEdge.ps1` 或任何软件安装逻辑。** |

两者均未被作为依赖引用，产物中不包含其任何文件。调整项本身（注册表路径、服务名、`powercfg` 参数等）属于 Windows 平台的公开事实性信息。

### 第 12 轮：批量参考 optimizerDuck 的「优化」取值

第 12 轮逐条核对了该项目的 `optimizerDuck/Domain/Optimizations/Categories/`（`AI.cs`、
`BloatwareAndServices.cs`、`Gpu.cs`、`Performance.cs`、`PowerManagement.cs`、`SecurityAndPrivacy.cs`、
`UserExperience.cs`，共 42 项），把其中的取值按我们的目录格式落地：**11 个新模块 + 9 个现有模块补充取值**。
同样**只取注册表路径/值名/取值与服务、计划任务名**，模块名与中文说明全部为本项目自写。

**明确没有采用的项（都在理由里写清了原因）**：

| 参考项 | 未采用的原因 |
|---|---|
| `Gpu.cs` 全部 8 项（AMD/NVIDIA/Intel 各若干） | 这些取值必须写到**具体显卡适配器**的注册表键 `…\Class\{4d36e968-…}\0000` 之类。适配器序号因机器而异，硬编码会在别的机器上打错显卡；而按厂商过滤需要表达式不支持的能力（`registryEach` 只能按子键名匹配，分不出 AMD/NVIDIA）。要做需先给引擎加「按适配器定位」。 |
| `BloatwareAndServices.ConfigureServices`（约 150 个服务的批量启动类型） | 与我们已有的分场景服务模块**语义冲突**（例如它把 `MapsBroker` 设为 AutomaticDelayedStart，而我们的 `SVC-03` 是禁用它），且是一次性的大范围改动。 |
| `Performance.DisableAccessibilityKeyboardHotkeys` | 会削弱粘滞键/切换键等无障碍功能的热键，而 `Flags` 数值语义易错，收益不足以承担这个风险。 |
| `SecurityAndPrivacy.DisableAutoLogger`（10 个 WMI 自动记录器会话） | 取值本身没问题，但这些键**普通用户读不到**（只有管理员可读），我们的预检与核验器都会给出误导性结论（前者报"阻塞"、后者读到"键不存在"从而给出没有证据的"已复原"）。要采纳需先给预检/核验器补上"提权才能读的键"这一类表达能力。 |
| `SecurityAndPrivacy.DisableLocationAndSensors` 里的 `lfsvc\Service\Configuration\Status` | 同上：该键普通用户读不到（预检会把它报成阻塞），因此单独去掉了这一条，其余 8 条保留。 |
| `PowerManagement.DisableHibernateAndFastStartup` | 它是 `powercfg /h off`，需要一个新操作类型（我们的 `hibernation` 处理器在第 8 轮作为死代码删除，重新实现要先补 schema 并用注册表 `HibernateEnabled` 做快照）。本机休眠本来就是关的，重做它还要为了验证临时造出十几 GB 的 `hiberfil.sys`，因此本轮没做。 |
| `PowerManagement.DisableUSBPowerSaving` | 走 WMI 逐设备改 `MSPower_DeviceEnable`，需要逐设备快照；我们的 `PWR-02` 已从电源计划层面关掉 USB 选择性暂停。 |
| `PowerManagement.InstallOptimizerDuckPowerPlan` | 需要分发**该项目的** `.pow` 文件（许可边界），而我们已经有 `PWR-07/08` 两条社区电源计划。 |
| `SecurityAndPrivacy.HideMeetNowButton` | 该值只对 Windows 10 有意义（参考实现自己也声明了 `Windows10Only`）。 |
| `DisableTelemetry` 里的 `Siuf\Rules\PeriodInNanoSeconds` | 参考实现是**删除**该值，我们的 `REG-01` 是设为 0（同样关闭该上报周期，且更容易精确回滚）。 |
| 任务栏「小组件」按钮相关值 | 见「受系统写保护的值」一节：`TaskbarDa` 与 `ShellFeedsTaskbarViewMode` 本机写不进去。 |

**取值方向的差异（一处，已写进模块说明）**：参考实现的
`SvcHostSplitThresholdInKB` 取「本机物理内存 KB」，我们的目录是静态的、算不出内存大小，因此取
`0xFFFFFFFF`（注册表里显示为 -1）——对任何内存小于 4 TB 的机器，效果都是「尽量不拆分服务宿主进程」，
与它的做法等价。`FlightSettingsMaxPauseDays`、`NetworkThrottlingIndex`、`FileSizeLimitInBytes`
三个值参考实现也用 `unchecked((int)0xFFFFFFFF)`，我们按同样的数值写入（JSON 里写作 `-1`）。

### 第 10 轮：批量参考 optimizerDuck 的「自定义」取值

第 10 轮新增的 35 个模块（分类 `UI` / `GAM` / `SYS`）是逐条核对 optimizerDuck 的
`optimizerDuck/Domain/Customize/Categories/`（`Preferences.cs`、`Desktop.cs`、`Gaming.cs`、
`SystemFeatures.cs`）后，**只取其注册表路径与开/关取值**实现的：

- 取值（路径、值名、DWORD 值）来自该项目；**模块名、中文说明、分类名全部为本项目自写**，
  未使用其名称、描述或任何本地化文本，也未复制任何源码。
- 明确未采用的两项：`GamePanelStartupTipIndex`（新手提示索引，不构成功能）、
  快捷方式箭头方案（依赖其随程序分发的 `blank.ico` 图标文件，本仓库不包含该图标）。
- 一处**未沿用**其取值方向：项目里"关闭窗口抖动最小化"要把 `DisallowShaking` 设为 `1`
  （其源码里 On=0 表示允许抖动），本项目按"真正关掉抖动"的方向设置为 `1`。
- 一处**实测修正**：电池百分比的值名在参考源码里是 `IsBatteryPercentageEnabled`，
  而工作单文档写的是 `ShowBatteryPercentage`（`config/modules.json` 按源码取前者）。

## 随工具分发的电源计划文件

`config/powerplans/` 下有两个 `.pow` 文件（Windows 电源方案导出格式），由用户提供、随工具一同分发：

| 文件 | 导入后的显示名 | 来源 |
|---|---|---|
| `ryan-dedicated-amd.pow` | AMD专用 | 社区电源计划，原名称 `Ryan Dedicated AMD`；文件内描述署名 **Richard & Yanyan** |
| `ryan-dedicated-intel.pow` | Intel专用 | 同上，原名称 `Ryan Dedicated Intel` |

它们只是电源设置的**数据**（注册表 hive 形式的方案导出），不含程序代码。工具用 `powercfg /import` 把它们导入到目录里固定的 GUID，
回滚时用 `powercfg /delete` 删除。若将来对外分发，请自行确认这两个方案原作者的授权意愿。

## 运行时组件

| 组件 | 许可 | 说明 |
|---|---|---|
| .NET 10（Windows Desktop Runtime，自包含发布） | MIT | 随安装包分发，因此安装包体积较大，但目标机器无需预装 .NET。 |
| Windows PowerShell 5.1 | 操作系统组件 | 引擎层运行于系统自带 PowerShell，不额外分发。 |
| Inno Setup 6 | Inno Setup License（允许自由分发安装器） | 仅用于构建安装包，不作为运行时组件。 |

## 未包含的内容

出于安全与许可两方面考虑，本项目**没有**包含：

- 任何第三方软件下载或静默安装（winget / 安装器下载等）。
- Edge 强制移除脚本。
- 其他项目的 UI 代码、图标或翻译资源。

## 发布前待办

1. 为本仓库自身确定并添加 `LICENSE` 文件。
2. 若后续在任何文件中复制或改写上述 GPL-3.0 / AGPL-3.0 项目的受版权保护源码，必须同时满足对应许可条款（含 AGPL 的网络服务源码提供义务），并随发行版保留许可与来源说明。
3. 正式分发前补充代码签名证书，并在安装包中配置 `SignTool`。
