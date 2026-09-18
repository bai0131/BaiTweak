# BaiWindowsTools

模块化、可审计、优先完全可逆的 Windows 10/11 优化工具箱。

项目包含两层：

- **PowerShell 引擎**（`toolkit.ps1` + `lib/` + `config/`）：数据与逻辑分离的优化引擎，带精确回滚账本、系统还原点与只读兼容性预检。可直接以文本菜单使用。
- **WPF 桌面应用**（`src/BaiWindowsTools.App`）：浏览模块、预设、预检报告与回滚历史，并通过提权执行服务应用与回滚。界面自身始终以普通权限（`asInvoker`）运行，只有写操作会请求管理员。

## 当前功能

- 12 个分类、99 个模块、9 个配置预设；预设可以**一键应用**（选中预设 → 一次确认 → 一批模块一次提交）。
- 预设包：隐私基础/完整、AI 全家关闭、游戏优化、综合推荐，以及新增的「资源管理器顺手包」「任务栏调整包」「游戏与显卡包」「系统功能包」。外观类的两个包**最后一步会重启资源管理器**，一次点击就能看到效果；预设里无法批量执行的模块（高风险、需要逐项选择、只读）会被跳过并在结果里说明原因。
- 界面与外观类自定义（`UI` 分类 24 个）：任务栏行为与外观、资源管理器行为、桌面图标、深色模式、Win11 经典右键菜单，以及一个「重启资源管理器」动作（改完外观用它让改动立即生效，可反复执行、无需回滚）。
- 游戏与显卡（`GAM` 6 个）：游戏模式、游戏栏、鼠标加速、全屏优化、硬件加速 GPU 调度、DLSS 指示器。
- 系统功能（`SYS` 5 个）：详细启动信息、名称解析、开发者模式、旁加载、长路径支持。
- 电源计划可以直接从随工具分发的 `.pow` 文件导入（`PWR-07` AMD 专用 / `PWR-08` Intel 专用），导入的计划在回滚时会被删除。
- 管理员权限自检测与 UAC 自动提权（桌面应用本身以 `asInvoker` 运行，只有执行服务需要提权）。
- JSON 模块定义（`schemaVersion=2`、`catalogVersion`、每个操作稳定 `operationId`），功能数据与执行逻辑分离。
- Apply 前捕获原始状态，Rollback 按事务账本精确恢复。
- 事务账本 v2：原子写入 + `.bak` 备份 + 命名 Mutex + 损坏时 fail-closed。
- 批量执行前创建系统还原点；创建失败时默认要求用户明确决定是否继续。
- 高风险模块必须输入 `yes` 二次确认。
- 批量模式自动排除交互式、高风险、只读、锁定模块。
- 同一模块有未回滚记录时拒绝重复 Apply，避免覆盖最初快照。
- 部分回滚失败时保留记录并标记为需要恢复，允许之后再次尝试。
- **被中断的 Apply 同样可以回滚**：工作进程被强杀（超时、取消、重启、断电）时会留下“运行中”的事务记录，它已落盘的操作代表真实发生过的修改，因此历史页照常允许按事务 ID 回滚，概览页也会把它计入「需要恢复」。
- 历史页按**不可变事务 ID** 勾选批量回滚（含「全选未还原」），并列出每次事务的逐操作明细：目标、原值 → 写入值、结果与错误信息。

### 事务被中断时会发生什么

引擎是**逐操作落盘**的：每个操作执行完立刻写入账本，然后才开始下一个。因此工作进程在 Apply 中途被杀（执行服务在超时 30 分钟或父进程取消时会强制结束它）会留下这样的记录——`state=Applying`、`hasChanges=false`，但前面已完成的操作与原始快照都在账本里。

`hasChanges=false` 的含义是“这次 Apply 没有正常收尾”，**不是**“系统没被改过”。所以：

- 该事务照常算作「尚未还原」，并继续**挡住该模块的重复 Apply**（否则新的 Apply 会把已被改过的值当成“原值”捕获，最初的原始快照就再也拿不回来）；
- 历史页把它显示为「中断待恢复」，勾选即可回滚，按已记录的操作逐项还原；
- 概览页把它计入「需要恢复」，并在消息里说明账本可能处于中断状态；
- 若进程在**首次操作落盘之前**就被杀，则没有任何操作记录、系统确实没被改过，此时如实显示为无需回滚，也不会谎报「需要恢复」。

判定这一点的逻辑只有一处实现（`lib/Journal.psm1` 的 `Test-JournalApplyActive`）：`Get-ModuleLastApply`、账本汇总、待恢复查询与只读接口全部调用它，避免各处各写一套后互相矛盾。

这一块有个**固有边界**：副作用发生在操作处理器内部，落盘发生在处理器返回之后。如果进程恰好死在“已经写进注册表、但还没落盘”的窗口里，这次修改不会留下快照，也就无法自动还原。逐操作落盘已经把窗口压到最小，但消不掉它——这是这类带账本的系统修改工具的固有代价。

### 历史页能看到什么

历史页读取 `state/journal.json`，把每次事务的每个操作都摊开展示，因为“改了哪些值、原值是什么”才是审计时真正要回答的问题：

- 列表列：模块、动作、状态、时间（UTC 存储、按本地时间显示）、操作数、异常（含失败操作时点名）、待还原；
- 选中任一行后，下方明细面板逐条给出 `operationId`、提供程序、目标路径、`原值 → 新值`（回滚事务标为“还原”）、以及引擎自己的说明或错误；
- 快照渲染按提供程序形状分别处理：注册表 `{exists,kind,data}`、服务 `{start,running}`、AC/DC、休眠、fsutil、任务数组等，而不是把原始 JSON 直接丢给用户；
- 旧版账本只有操作条数（`ops` 为数字）时，界面如实说明“没有逐操作明细”，不会凭条数编造内容。

## 运行

### 桌面应用（已接通实时状态、写操作与回滚）

```powershell
dotnet run --project src\BaiWindowsTools.App
```

或在安装后从开始菜单启动「BaiWindowsTools 系统优化工具箱」。

界面包含六个页面：概览、优化模块、配置预设、历史与回滚、兼容性预检、日志与设置。只读查询以当前用户权限直接执行；应用与回滚经提权执行服务完成（会弹一次 UAC）。

概览页会显示引擎实时状态（引擎版本、系统还原点、未还原变更、需要恢复、模块实时状态分布），并提供「刷新实时状态」按钮。优化模块页的状态列优先使用引擎实时状态，实时查询不可用时回落到预检报告快照。

界面上的**只读查询以当前用户权限直接执行**（读取状态不应该触发 UAC）；只有将来会修改系统的动作才会经由需要管理员的执行服务。两条路径都调用同一份 `engine-api.ps1`，因此状态判定只有一处实现。

### 命令行引擎（可执行优化）

1. 双击 `Start.bat`。
2. 接受 Windows UAC 管理员权限请求。
3. 输入分类或模块编号并按回车。
4. 每个模块详情页都会展示具体注册表路径、服务、任务或命令。

也可以从 Windows PowerShell 5.1 运行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\toolkit.ps1
```

运行全量只读兼容性预检（不会请求提权、不会应用优化）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\toolkit.ps1 -Validate
```

可用 `-ReportPath logs\my-report.json` 指定报告路径。TUI 主菜单中的 `V` 也会执行相同预检。本机验收结果为：99 个模块全部可用（0 个警告、0 个阻塞、0 个按设计锁定）。

不建议直接在 PowerShell 7 中运行，部分系统管理命令与 `Checkpoint-Computer` 的可用性不同。

## 只读引擎接口

`engine-api.ps1` 是引擎与界面/执行服务之间的只读接口，只接受三个动作：

| 动作 | 内容 |
|---|---|
| `GetStatus` | 引擎与目录版本、账本统计、还原点状态、全部模块的实时状态 |
| `ListDnsAdapters` | 网卡、当前 DNS、静态/DHCP 来源，以及目录声明的 DNS 提供商 |
| `ListAppxCandidates` | 可处理后端运行限制的应用候选（已按共享白名单过滤） |

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\engine-api.ps1 -Action GetStatus -OutputPath logs\status.json
```

设计要点：

- 动作名由调用方从**封闭集合**中选择，客户端无法让引擎执行任意命令或注册表路径。
- 结果通过 **UTF-8 文件**交换而不是 stdout：中文适配器名经控制台管道传递时会因父子进程代码页不一致而被破坏，实测会产出非法 JSON。
- 所有脚本以 **UTF-8 BOM** 保存：Windows PowerShell 5.1 会把无 BOM 文件按 ANSI 解码，从而损坏中文内容。
- `ListAppxCandidates` 在非提权时无法枚举 `-AllUsers`，会回退到当前用户范围并通过 `scope` 字段如实上报，不会让调用方误以为看到了全部包。
- AppX 保护白名单只存在于 `lib/AppxPolicy.psm1`：这属于安全判断（误删运行时会破坏系统），文本界面与引擎接口共用同一份实现。

## 执行模型（写操作）

写操作（`Apply` / `Rollback` / `CreateRestorePoint`）经由**提权执行服务**完成，界面自身始终保持普通权限：

```
WPF 界面（asInvoker，中完整性）
  → 创建命名管道服务端，生成随机管道名 + 会话 nonce，以 runas 启动执行服务（此处出现 UAC）
  → 管理员执行服务（requireAdministrator，高完整性）作为管道客户端连接
  → 执行服务调用 engine-exec.ps1，并把进度事件实时转发回界面
  → 执行器逐操作捕获原始状态并即时写入事务账本
```

**管道方向不能反过来。** 高完整性（提权）进程创建的管道会被强制完整性标签保护，中完整性的界面进程连接时会直接得到“访问被拒绝”（`Access is denied`）。因此必须由普通权限的界面创建管道，提权服务作为客户端连接——高完整性可以访问低完整性的对象，反之则不行。这个错误只有在真实提权环境里才会暴露，进程内的假执行服务测试永远发现不了。

另一个同类陷阱：提权启动必须 `UseShellExecute = true`（`Verb = "runas"`），而该模式下 .NET **不使用** `ArgumentList`，必须自行拼接带引号的命令行；否则执行服务收不到任何参数会立刻退出。

执行服务把启动失败写入 `%TEMP%\BaiWindowsTools-engine-host.log`：它以隐藏窗口运行，`Console.Error` 看不到，否则用户只能看到一个退出码。

### 无人值守验收命令

```powershell
# 只读往返：验证 runas → 命名管道 → nonce 校验 → 执行服务（不改动系统）
BaiWindowsTools.App.exe --engine-check
# 报告：logs\engine-check.log，含耗时、模块数、事件数

# 完整写链路：通过提权服务对一个模块执行 Apply 再 Rollback
BaiWindowsTools.App.exe --engine-cycle REG-01
# 报告：logs\engine-cycle-REG-01.log，含两个阶段的进度事件与账本事务状态

# 高风险模块需要显式确认，否则执行入口会在启动任何进程之前就拒绝
BaiWindowsTools.App.exe --engine-cycle SVC-08 --risk

# 交互式模块（DNS）的选项经文件传入——不能走命令行，JSON 里的引号会被命令行解析吃掉
BaiWindowsTools.App.exe --engine-cycle NET-01 --options-file logs\dns-options.json
```

选项文件的格式就是 `EngineRequest.Options` 的形状：`{ "<operationId>": <该操作的选项对象> }`。高风险与交互式模块此前无法走通诊断模式，所以 DNS 一直没能在真机上验证；这两个开关就是为此补的。

`engine-exec.ps1` 在执行任何系统变更之前完成全部校验，失败即关闭：

| 校验 | 行为 |
|---|---|
| 模块 ID 存在性 | 未知 ID 直接拒绝 |
| 锁定模块 | 一律拒绝（无法完全可逆） |
| 高风险模块 | 必须在 `-ConfirmedRiskIds` 中显式确认（执行器只记录确认，强制在此完成） |
| 交互式模块 | 需要专用选项对话框，本阶段拒绝 |
| 目标用户 SID | 与执行进程不一致时拒绝，避免改到错误账户的 HKCU |
| 还原点策略 | `Required` 失败即中止；`AttemptAndContinueOnFailure` 记录警告后继续；`Skip` 跳过 |

主机侧会**再次**校验同一批条件，因此错误请求在启动任何进程之前就被拒绝。

界面上的执行约束：

- 锁定模块的应用与回滚按钮均禁用，并显示原因。
- 交互式模块（DNS / AppX 勾选）禁用并说明需要专用对话框。
- 高风险模块的确认对话框会逐项列出模块与影响，并默认要求创建还原点（可手动勾选跳过）。
- 执行进度逐条显示，完成后自动刷新实时状态与历史页。
- 无论成功失败，界面都直接展示结果，不会静默吞掉错误。

### 写入前必须证明“能回滚”

工具不会写入它无法还原的东西。应用任何模块之前，引擎会逐个检查注册表操作的可逆性：如果目标值当前不存在（意味着回滚需要删除它），就先真实地写入再删除一次，确认删除确实生效。

这是从一台真实机器上的缺陷中学到的：某个策略值被外部组件钉住——删除不报错，值却立刻写回。旧实现把这种情况报告成“已删除新建值”，等于告诉用户已经还原，实际没有。修复后的行为：

- **无法回滚的模块整体拒绝执行**，不会先写一部分再发现回不了头。
- 可逆性探针本身可能触碰系统，因此校验在事务开始**之后**执行，任何副作用都会进入账本（状态标为 `Failed`；若确实留下了值则标为 `RecoveryRequired`），不会成为未记录的变更。
- 回滚删除后会**重新读取并核对**，删除未生效时报告失败并说明原因，不再谎报成功。

## 交互式模块

两个模块需要用户先做出选择，因此界面会先弹出专用对话框：

| 模块 | 选择内容 | 选项键 |
|---|---|---|
| `NET-01` DNS 切换 | 网卡 + DNS 提供商（来自目录声明，界面不硬编码服务器地址） | `NET-01.op01` |
| `APP-01` 预装应用后台运行限制 | 勾选要限制的应用（枚举范围如实显示：全部用户 / 仅当前用户） | `APP-01.op01` |

流程：点击应用 → 对话框选择 → 确认框 → 提权执行。取消选择则**不发出任何请求**。

选项以 **`operationId` 为键**传递（`EngineRequest.Options`），执行服务据此定位到具体操作，再经 JSON 文件交给执行入口——不用命令行传参，避免引号与编码问题。早期实现用位置索引对应选项，目录一旦重排操作顺序就会把选项错配给别的操作，因此已改为按键查找。

缺少选项、选项文件损坏都会在执行任何系统变更之前被拒绝，并明确指出是哪个 `operationId` 缺少选项。

DNS 切换对正在连接中的网卡会额外提示“会短暂影响解析”；AppX 限制只写当前用户的后台权限注册表值，**不卸载应用、不删除文件**，回滚逐值恢复。

## 构建与打包

```powershell
# 还原与构建整个解决方案
dotnet build BaiWindowsTools.slnx -c Release

# 运行全部 .NET 测试（契约 41 + 执行主机 31 + 桌面应用 166）
dotnet test BaiWindowsTools.slnx -c Release

# 一键发布 + 校验 + 打包（推荐）
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

### 账本维护：清理已还原记录

账本是逐操作落盘、每次提交整文件原子重写的，所以会随使用变大。已还原的记录不可能再被回滚，删掉不损失回滚能力、只损失审计历史：

```powershell
# 只删不再代表「未还原变更」的记录（不碰系统，只动账本；改前内容备份为 journal.json.bak）
powershell -NoProfile -ExecutionPolicy Bypass -File toolkit.ps1 -PruneReverted
```

规则只有一条，并且**完全复用引擎自己的 `Test-JournalApplyActive`**（「尚未还原」的唯一实现），因此不会出现第二套语义：

- `Test-JournalApplyActive` 为真的一律**保留**——它们代表仍待还原的真实变更，删掉就等于丢掉唯一的回滚依据；
- 其余 Apply 记录可删：已还原、失败且无改动、以及空操作（全部操作被跳过）的记录；
- 回滚记录默认只在已还原时删；状态非 `Reverted` 的「回滚出过问题」记录是一次异常的痕迹，默认保留，只有显式加 `-IncludeProblemRecords` 才删。

清理会在与引擎相同的 Mutex 下进行，并在清理前后各报一次「待还原条数」——两者不一致会直接报错退出，因为那意味着判定写错了。不需要管理员（只动账本文件），账本位于 `ProgramData` 且权限不足时会明确提示。

安装包输出：`publish\installer\BaiWindowsTools-0.1.0-x64-setup.exe`（约 69 MB，含自包含 .NET 运行时）。

### 为什么用 build-installer.ps1 而不是手敲命令

曾经真实发生过一次打包事故：`publish\engine` 里残留着**修复前**的执行服务，安装包照常编译成功、安装也成功，但用户点击应用时必然失败。手工命令不会发现这一点。

`installer\build-installer.ps1` 在打包前会断言：

- 执行服务的产物时间**不早于**该项目最新源码（直接检测旧二进制）；
- 产物里存在当前代码的诊断标记（确认打包的是本项目）；
- 暂存目录包含全部 10 项必需资产（曾漏掉 `config\` 与 `Start.bat`）；
- 只读接口、写操作入口与全部 `lib` 模块都在包里。

任何一条不满足就会中止并指出原因，而不是产出一个能安装但会在运行时失败的包。

### 无人值守验收

桌面应用内置诊断模式，用于在没有屏幕截图的环境下验收界面：它会启用 WPF 绑定跟踪、逐页强制布局，并导出每页可见文本与绑定错误数量。历史页还会主动选中第一条记录——逐操作明细模板只在选中后实例化，否则它的绑定错误永远不会被发现。

```powershell
publish\app\BaiWindowsTools.App.exe --ui-selfcheck
# 生成 logs\ui-selfcheck.log；[binding-errors] count=0 表示所有绑定均已解析
```

安装包支持仅当前用户安装，便于在不触发 UAC 的情况下验收：

```powershell
.\BaiWindowsTools-0.1.0-x64-setup.exe /CURRENTUSER /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR="$env:TEMP\bwt-test"
```

**注意 `/DIR` 只在全新安装时生效。** Inno Setup 默认 `UsePreviousAppDir=yes`：如果这台机器上已经装过本工具，静默安装会**直接升级原目录**并忽略 `/DIR`（实测：指定 `/DIR` 到临时目录，结果升级了原有的 `D:\BaiWindowsTools\`，安装目录里的 `config/` 与 `config/powerplans/` 都被更新）。这是 Inno 的既定行为，不是缺陷，但验收时要知道——想装到干净目录，先卸载或改 `.iss` 的 `UsePreviousAppDir`。

## 目录

```text
BaiWindowsTools/
├─ Start.bat                       # 命令行引擎入口
├─ toolkit.ps1                     # 提权、加载模块、启动 TUI / 预检
├─ engine-api.ps1                  # 只读引擎接口（供界面与执行服务调用）
├─ engine-exec.ps1                 # 写操作执行入口（校验 + 事件流 + 事务账本）
├─ config/
│  ├─ modules.json                 # 99 个功能模块（schemaVersion 2）
│  ├─ powerplans/                  # 随工具分发的电源计划 .pow（PWR-07 / PWR-08 用）
│  ├─ profiles.json                # 5 个批量配置预设
│  └─ *.schema.json                # 两份 JSON Schema（draft 2020-12）
├─ lib/                            # PowerShell 引擎
│  ├─ Admin.psm1                   # 管理员检测与 RunAs
│  ├─ AppxPolicy.psm1              # AppX 保护白名单（界面与引擎共用）
│  ├─ EngineApi.psm1               # 只读查询实现（状态/DNS/AppX/还原点）
│  ├─ Paths.psm1                   # 状态/日志路径解析（与桌面应用同一套优先级）
│  ├─ Journal.psm1                 # 事务账本 v2（原子写入、备份、Mutex）
│  ├─ Modules.psm1                 # JSON 加载、条件与状态检测
│  ├─ Executor.psm1                # Apply/Rollback 执行引擎
│  ├─ RestorePoint.psm1            # 系统还原点
│  ├─ Preflight.psm1               # 全量只读兼容性预检
│  └─ Tui.psm1                     # 文本界面
├─ src/
│  ├─ BaiWindowsTools.Contracts/   # 目录与协议契约（请求/事件/结果 DTO）
│  ├─ BaiWindowsTools.App/         # WPF 只读桌面界面（asInvoker）
│  └─ BaiWindowsTools.EngineHost/  # 管理员执行服务（命名管道 + nonce，requireAdministrator）
├─ tests/                          # PowerShell 测试（11 套：账本/处理器/事务/预检/只读接口/写入口/还原点诚实性/可逆性/交互式选项/事务级回滚/非注册表处理器回滚）
│  └─ HandlerRoundTrip.Verify.ps1  # 真机往返核验器：逐操作比对 Apply 前后的系统实际值
├─ tests-dotnet/                   # .NET 测试（契约 / 执行主机 / 桌面应用）
├─ installer/Inno/                 # Inno Setup 安装脚本
├─ portable.marker                 # 便携模式标记（源码树内让账本留在本目录）
├─ logs/                           # 预检报告与界面自检报告（便携模式）
├─ state/                          # 回滚账本（便携模式，文件为 journal.json）
└─ publish/                        # 发布与安装包输出
```

## 可逆性模型

事务账本（`state/journal.json`）是主要的还原依据；系统还原点是附加保护，且工具**不会谎报它可用**。

### 系统还原点的诚实判定

工具不会因为 WMI 类存在就宣称“系统保护已开启”。判定顺序为：组策略 `DisableSR` → 服务状态 → 卷影副本存储是否存在 → 系统自身记录的还原点。无法判定时按不可用处理（保守），并在界面与预检结果中说明原因。

如果系统还原被组策略禁用或本机没有卷影副本存储（常见于被优化工具精简过的系统），工具会：

- 在界面上明确显示“⚠ 系统还原被组策略禁用，当前无法创建还原点”；
- 在 `Required` 策略下**中止**执行（不留半成品）；
- 在 `AttemptAndContinueOnFailure` 策略下记录警告后继续；
- **绝不擅自修改该策略**——那属于用户的机器策略决定。

需要启用系统还原时，以管理员身份删除以下值后重试：

```powershell
Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore' -Name DisableSR
Enable-ComputerRestore -Drive "$env:SystemDrive\"
```

### 每个变更记录的内容

每次 Apply 的原状态存入账本：

- 注册表：记录键和值是否存在、原值类型和原数据；原值不存在时 Rollback 删除工具新建的值。
- 服务：记录精确的 `Start` 数字值和执行前是否正在运行。
- 计划任务：只记录执行前处于启用状态且实际被禁用的任务。
- 电源计划：记录执行前的电源计划 GUID；如果本次是从 `.pow` 文件导入的计划（`PWR-07`/`PWR-08`），额外记录「本次创建」标记与固定 GUID，回滚时据此把导入的计划删除，机器上不会留下多余方案。
- 电源设置：分别记录 AC 和 DC 原值。
- DNS：记录网卡、静态/DHCP 来源和原服务器地址。
- AppX：不卸载应用，只限制后台权限，并记录限制前的注册表状态。
- 动态注册表项：逐个捕获所有实际匹配的子键和值。

还原时的不说谎约定（都有对应的回归测试）：

- **注册表**：删除后重新读取核对，删除没生效就报失败并说明可能被外部策略钉住。
- **服务**：优先经服务控制管理器恢复启动类型（与 Apply 方向对称），**写回后读回核对**；启动类型确实没还原时报失败。若配置已还原但服务重启失败，则如实说明「配置已还原、重启后生效」——既不谎报，也不把事务卡成待恢复。
- **DNS**：按地址族分别读回核对静态 DNS 是否精确复原；原本就是静态配置、快照里却没有地址时**拒绝重置为 DHCP**，因为那会直接抹掉用户的原始配置（这正是曾经发生过的缺陷）。
- **电源设置**：恢复后读回 AC/DC 并比对，不一致就报失败——`powercfg` 可能接受命令却把值钳到别的数字，只看退出码发现不了。
- **计划任务**：若捕获时任务正在运行，重新启用后会再把它启动起来；启动不了则如实写进说明，不假装已完全复原。
- **AppX**：回滚走的是会「删除后重新读取核对」的注册表还原路径，因此「删除没生效」同样会被报成失败。
- **计划任务**：逐个禁用并在错误信息里点名失败的任务，不再一遇错就整体抛出（否则既不知道是哪个任务，也会放弃其余本可禁用的任务）；原本正在运行的任务会一并恢复运行状态。
- **只读命令模块的诊断**：只读与空操作模块不产生变更，账本里因此没有可回滚的记录。`--engine-cycle` 会确认账本里确实存在未还原的 Apply 记录，没有就把这一轮判为 OK 并写明原因，而不是每次都给一个需要人工解释的失败。
- **没有快照的操作**：应用时捕获失败即中止、绝不写入，因此「无快照」等于「没改过系统」，回滚按「无需还原」处理。否则一次失败的操作会让模块永久无法再次 Apply。反过来说，若某条记录**有**后置状态却缺快照，说明确实改过又无法还原，此时仍然如实报失败。

### 有些任务无法被管理员修改（用 optionalTasks 声明）

Windows 会把部分计划任务的 ACL 设成管理员只有读取+执行（例如 `\Microsoft\Windows\Application Experience\SdbinstMergeDbTask` 与 `\Microsoft\Windows\WindowsAI\Recall\PolicyConfiguration`，其安全描述符里 `BA` 只有 `FRFX`）。实测**连 `schtasks /change` 也是「拒绝访问」，只有 SYSTEM 能改**。

工具**不会去绕过操作系统的 ACL**——那不属于「可逆优化」的范畴。因此改为在目录里声明这类任务，让它们不参与「必须全部成功」的判定：

```json
{ "type": "task", "operationId": "TSK-01.op01", "path": "\\Microsoft\\Windows\\Application Experience\\",
  "optionalTasks": ["SdbinstMergeDbTask"] }
```

规则刻意收得很紧，避免声明顺手掩盖真实故障：

- **只有「目录已声明 + 失败原因确为权限不足」才跳过**，并把原因写进账本与进度事件；
- 权限判定按**错误类别与 HRESULT**（`ErrorCategory.PermissionDenied` / `0x80070005`），不匹配错误文本——那串「拒绝访问。」是本地化的；
- 未声明的任务失败、以及声明了却并非权限不足的失败，**仍然算失败**；
- 能改的任务照旧禁用（先尝试，失败才谈跳过），因此是「尽量做，做不了才跳」；
- 一个都没改成时该操作记为「跳过（无操作）」，而不是「成功禁用了 0 个」。

因此 `TSK-01` 现在报「已禁用 4 个任务；跳过 SdbinstMergeDbTask(权限不足，目录已声明为可跳过)」并整体成功，其余 4 个任务仍被真实禁用、回滚逐值复原。

### 已移除的不可逆功能

**Winsock 重置**与**临时文件与回收站清理**曾以「锁定模块」的形式留在清单里（引擎拒绝运行，因为无法满足"完全可逆"）。
2026-09-18 起这两项**已从目录中彻底删除**，界面上不再出现：

- 与其留一个点不动的占位项，不如不显示——用户当时的要求就是"不显示了"。
- 引擎里 `locked` 这个操作类型**仍然保留且被测试覆盖**（`tests\OperationHandlers.Tests.ps1` 与合成目录的端到端用例），
  将来若要重新引入不可逆功能，机制还在，只是不再靠占位模块表达。

需要这两个功能时，请用系统自带命令：`netsh winsock reset`、磁盘清理 / 存储感知。

AppX 移除也没有实现为卸载。卸载可能删除包文件，`Add-AppxPackage -Register` 无法保证恢复已删除的二进制文件，因此当前 `APP` 分类只实现后台运行限制。

## 高风险模块

下列模块不会被批量执行，必须进入模块详情页并输入 `yes`：

- `REG-12` NTFS 8.3 短名与 LastAccess 调整。
- `SVC-02` Windows Search 索引降级。
- `SVC-08` 打印/扫描服务调整。
- `SVC-09` SysMain、手写、指纹等后台服务调整。
- `PWR-03` 处理器性能提升模式。
- 所有标记 `needConfirm: true` 的后续模块。

## 测试

`.bak` 文件**不是归档**：每次原子写入都会把改写前的 `journal.json` 变成 `journal.json.bak`，所以任何一次 Apply/Rollback 都会覆盖它，不要把重要历史指望在它上面。

PowerShell 引擎（11 套）：

```powershell
foreach ($t in 'JournalRoundTrip','OperationHandlers','TransactionJournal','Preflight','EngineApi',
               'EngineExec','RestorePoint','Reversibility','InteractiveOptions','TransactionRollback',
               'HandlerRollback') {
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\tests\$t.Tests.ps1"
}
```

`.NET`（238 个用例）：

```powershell
dotnet test BaiWindowsTools.slnx -c Release
```

测试只使用 `%TEMP%` 和临时 `HKCU:\Software\BaiWindowsTools*Test` 注册表键，结束时会自动清理，不修改正式模块使用的系统设置。系统级服务/任务/DNS/AppX 测试只在可恢复环境中进行。

`HandlerRollback.Tests.ps1`（69 条断言）专门覆盖**非注册表处理器**（service / task / fsutil / powercfg / powerplan / dns / appxBackground / command）的回滚语义。这些路径此前完全没有测试——`OperationHandlers.Tests.ps1` 只覆盖 registryAppend/registryEach/locked，`TransactionRollback.Tests.ps1` 只覆盖 registry——也正因为如此，它们从未被验证过，真机核验一跑就暴露出若干缺陷（见「非注册表路径的真机核验」）。该文件不需要管理员权限，也不改动系统：用合成记录验证判定逻辑，用不存在的服务/包触发真实失败路径。

### 非注册表路径的真机核验

服务、计划任务、电源、fsutil、DNS 这些路径无法靠桩验证，必须真的改一遍系统再回滚。`tests\HandlerRoundTrip.Verify.ps1` 就是为此准备的：对指定模块执行真实 Apply → Rollback，再用与引擎同源的语义**逐操作读取并比对系统实际值**，最后核对账本（Apply 成功、回滚事务 `Reverted`、不留下未还原记录）。

```powershell
# 服务 / 计划任务 / 电源 / fsutil 等，逗号分隔
powershell -NoProfile -ExecutionPolicy Bypass -File tests\HandlerRoundTrip.Verify.ps1 -ModuleId SVC-03,TSK-05,PWR-02,REG-12

# 交互式模块（DNS / AppX）的选项经文件传入，形状与引擎的 --options-file 一致：
#   { "NET-01.op01": { "nicIndex": 17, "servers": ["1.1.1.1"], "dhcp": false } }
powershell -NoProfile -ExecutionPolicy Bypass -File tests\HandlerRoundTrip.Verify.ps1 -ModuleId NET-01,APP-01 `
    -OptionsFile logs\sweep-options.json
```

它会区分三种容易被混淆的情况：

- **真正的失败**：状态没复原，或回滚事务不是 `Reverted`，或留下了未还原记录。
- **合法地无需回滚**：Apply 成功但本机本来就没有需要改动的东西（账本记 `hasChanges=false`），按设计不存在回滚记录。
- **空转（`vacuousModules`）**：本机没有该模块可核验的对象（AppX 模式没匹配到包、任务夹为空、服务不存在）。此时 pre 与 post 必然相等，但那是空转而不是复原证据，会在结论里单独列出，**绝不当作通过**。

本机最近一次核验结果：SVC-01/03/08、TSK-02/03/04/05、PWR-01/02/03、REG-12、APP-01、NET-01 共 13 个模块逐值复原全部通过（其中 TSK-05 属「合法无需回滚」）。`APP-02` 的 patterns 在本机匹配到 0 个包，因此被列为空转而非验证。

## 安装与卸载行为

- 安装包默认安装到 `Program Files`（需要管理员）；也支持 `/CURRENTUSER` 仅当前用户安装。
- 安装目录内只放**只读内容**：程序、`config/`、`lib/`、`toolkit.ps1`、`engine/`。这些被视为受信任的可执行输入，普通用户不应修改。
- **卸载不会触及回滚账本**，也不会弹出任何询问窗口。可变数据位于安装目录之外，因此卸载进程在结构上就碰不到它，而不是依赖卸载脚本的判断。

### 数据位置解析

状态与日志**不在安装目录内**（安装在 `Program Files` 时，非管理员对安装目录只读）。桌面应用与 PowerShell 引擎使用同一套优先级，两者必须保持一致，否则界面会读取与引擎不同的账本：

| 优先级 | 条件 | 状态目录 |
|---|---|---|
| 1 | 设置 `BAIWINDOWSTOOLS_STATE_DIR` / `BAIWINDOWSTOOLS_LOGS_DIR` | 使用该路径（测试与 CI 使用） |
| 2 | 内容根目录存在 `portable.marker` | `<根>\state`、`<根>\logs`（便携/开发模式） |
| 3 | 否（安装版默认） | `%ProgramData%\BaiWindowsTools\State` |
| 4 | ProgramData 不可用 | `%LOCALAPPDATA%\BaiWindowsTools\State` |

界面「日志与设置」页会显示当前实际使用的存储模式与路径。本仓库根目录带有 `portable.marker`，因此在源码树中运行时账本仍位于 `F:\BaiWindowsTools\state`。

## 当前限制与下一步

1. **写操作与交互式模块均已接通**：`Apply` / `Rollback` / `CreateRestorePoint` 经提权执行服务与事务账本完成；DNS 切换（`NET-01`）与 AppX 后台限制（`APP-01`）已提供专用选择对话框。
2. **历史页支持按事务批量回滚**，并可展开查看每次事务的逐操作明细；账本本身仍应视为只读，不要手工编辑 `state/journal.json`——需要瘦身时用 `toolkit.ps1 -PruneReverted`（见「账本维护」）。
3. **真机验证进展**：服务、计划任务、电源计划、电源设置、fsutil、DNS、AppX 后台限制均已完成真机 Apply → Rollback 逐值核验（15 个模块逐一检查、0 项失败，其中 14 个逐值复原通过，见「非注册表路径的真机核验」）；两个只读的命令模块 `MNT-02`（SFC + DISM 扫描）与 `MNT-04`（启动项查看）也已在真机跑通 apply（`MNT-02` 整轮约 3 分钟，两个命令都返回 0，远低于执行服务 30 分钟的超时）。仍存疑：`APP-02` 的 patterns 在核验机器上匹配 0 个包，因此只验到了「无匹配则空操作跳过」这条路径；`AI-04` 的任务夹对普通用户不可见，其 Apply 行为已确认但「逐值复原」缺乏证据。
4. **创建还原点失败不再谎报成功**：`MNT-01` 此前会报告「Succeeded」，而还原点根本没创建（原因只留在明细里）。原因是该处理器无条件返回 `skipped`，而模块级成功统计会排除跳过的操作。现在只有成功才算跳过，失败会如实报 `Failed` 并带上真实原因（例如「系统还原被组策略禁用…」）。对一个专门给用户留后路的模块，这是最危险的失败方式——用户会以为有还原点可退。
5. **目录加载期会校验操作类型**：每个操作的 `type` 必须是引擎真正支持的类型，否则加载即失败并点名。这堵住了「写错类型要等到改系统时才暴露」以及「某个处理器没进 schema 却能被声明」这两条路（曾经的 `hibernation` 就是这样：目录与 schema 都没有它，快照还是代理值；现已删除）。
6. **只读模块的入账取舍**：`MNT-02` / `MNT-04` 这类只读模块的 Apply 也会在账本里落一条记录（`hasChanges=false`），历史页看起来像「已应用」而实际什么都没应用，反复运行会累积。保留它的好处是命令输出被存进账本、事后可查；不需要时用 `toolkit.ps1 -PruneReverted` 清掉即可。
7. **DNS 的混合地址族未覆盖**：核验机器是「静态 IPv4 + 无静态 IPv6」，因此只验到了静态 IPv4 分支；「静态 IPv6 + DHCP IPv4」需要在另一台机器或另一个网卡上验证。
8. **受保护的计划任务**已用目录级 `optionalTasks` 处理（见「有些任务无法被管理员修改」），`TSK-01` 现在可完全成功。
9. **代码签名**：当前安装包未签名，正式分发前需配置证书并在 `.iss` 中启用 `SignTool`。**自用与朋友间使用不需要它**。

## 参考与许可证

功能清单和底层 Windows 调整方式参考了：

- [optimizerDuck](https://github.com/itsfatduck/optimizerDuck) — GPL-3.0。
- [RyTuneX](https://github.com/rayenghanmi/RyTuneX) — AGPL-3.0。

本仓库没有包含其源码、UI、资源文件、Edge 移除脚本或软件安装逻辑。详细来源与分发前待办见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。若未来复制或分发上述项目的受版权保护源码，需要遵守对应的 GPL-3.0 / AGPL-3.0 条款。

## 重要提示

- 第一次正式使用前，建议先从主菜单手动创建还原点。
- 不要手工编辑或删除 `state/journal.json`。
- Windows 更新可能移除或重命名服务、任务、策略；可选对象不存在时模块会安全跳过。
- “低风险”不等于“零副作用”，Apply 前应阅读模块说明。
