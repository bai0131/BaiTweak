# AGENTS.md — 在本仓库工作的硬规则

> 任何 AI / 自动化 agent 在 `F:\BaiWindowsTools` 里动手之前，先读这一份。
> 详细背景按需再读：`UI-HANDOFF.md`（做界面美化）· `HANDOFF.md`（引擎与项目现状）· `README.md`（面向使用者的说明）· `THIRD_PARTY_NOTICES.md`（外部项目与许可）。

## 这个项目是什么

Windows 优化工具箱，四层结构：

- **PowerShell 引擎**（`lib/` + `config/` + `engine-exec.ps1` / `engine-api.ps1`）：把目录里的模块变成真实的系统调整，并把每个操作的原值写入可回滚账本。
- **WPF 桌面界面**（`src/BaiWindowsTools.App/`）：浏览模块、应用、回滚、审计、预检。
- **提权执行服务**（`src/BaiWindowsTools.EngineHost/`）：界面以普通权限运行，写操作时由它请求 UAC 并执行。
- **Inno Setup 安装包**（`installer/`）。

**定位：自用 + 朋友间使用，不对外发布**，因此**代码签名不用管**。
**本仓库现在是 git 仓库**（用于发布到 GitHub）。提交前务必确认 `state/`、`logs/`、`publish/`、`ui.json`
**没有被加进来** —— 它们含本机运行状态与诊断信息，已在 `.gitignore` 里。`git status` 里若出现这些路径，说明 `.gitignore` 被破坏了。

**部分交接文档不随仓库分发**（`HANDOFF.md`、`START-HERE.md`、`UI-HANDOFF.md`、`CUSTOMIZE-CANDIDATES.md`、
`mockups/README.md`、`mockups/round18-shell-and-overview.html`）：它们含本机状态与个人操作痕迹，只留在作者本地。
所以下面「文档地图」里指向它们的条目在公开仓库中是**悬空的** —— 这是有意的，不是文件丢了。
界面文案、提交说明、文档、给用户的回复，**一律用中文**。

## 绝对不要碰

除非用户明确要求并知晓后果，否则不要修改下列任何一处：

1. **`lib/` / `engine-api.ps1` / `engine-exec.ps1` 里的执行与回滚语义。**
   这些路径已在真机上做过 apply → rollback → **逐值核对**。改动会让既有验证全部失效，而验证成本很高。
2. **`src/BaiWindowsTools.EngineHost/`** —— 提权执行服务，是安全边界，改动风险最高。
3. **界面的权限模型**：`src/BaiWindowsTools.App/app.manifest` 必须保持 `asInvoker`。
   界面自身永远以普通权限运行；**只有点 Apply / Rollback 时才由执行服务请求一次 UAC**。让界面自己提权会破坏整个安全设计。
4. **`state/journal.json`（回滚账本）**：不要手工编辑。需要瘦身用 `toolkit.ps1 -PruneReverted`。
   另注意 `state/journal.json.bak` **不是归档**，是一次轮转的副本，任何一次 Apply/Rollback 都会覆盖它。
5. **`config/modules.json` 的语义字段**：`type` / `operationId` / `path` / `name` / `startup` / `data` / `service` 等与执行器和账本快照强耦合。
   **文案字段可以改**：`desc`、模块 `name`。
6. **`config/modules.json` 的 `catalogVersion`**：`engine-exec.ps1` / `engine-api.ps1` 会把它传给 `Initialize-Journal`，而账本里记录的版本与之不一致时**会抛错**（fail-closed）。也就是说改这个版本号会让磁盘上已有的账本**直接不可读**，回滚能力全废。**纯新增字段不需要改它。**
7. **"看起来能简化"的既有设计**。这个项目对「如实上报、绝不谎报成功」有大量刻意安排，例如：
   跳过（skipped）的操作不算成功、失败且无快照的操作算「无需还原」而不是「还原失败」、DNS 静态配置缺快照时**拒绝**重置为 DHCP。
   它们都是踩过真实缺陷后的结论，简化会重新引入 bug。**先读 `HANDOFF.md` 的「必须知道的坑」再动引擎。**

## 编码规则（都是踩过的坑）

- **`.psm1` / `.ps1` 必须带 UTF-8 BOM。** Windows PowerShell 5.1 会把无 BOM 文件按 ANSI 解码，中文字符串会损坏并直接语法报错。用编辑工具新建脚本后务必补 BOM。
- **`config/*.json` 相反：必须无 BOM**（现有四个都是），并且用 `Get-Content -Raw -Encoding UTF8` 读取。
- **不要用 stdout 跨进程传 JSON**：中文会因为父子进程代码页不一致而损坏，用文件。
- **改动 `config/modules.json` 时不要整体重新序列化**（`ConvertFrom-Json` → `ConvertTo-Json` 回写）：那是手工排版的文件，重排会产生巨量无意义 diff。用精确文本替换。

## 改完必须验证

```powershell
cd F:\BaiWindowsTools

dotnet build BaiWindowsTools.slnx -c Release
dotnet test  BaiWindowsTools.slnx -c Release      # 必须 238 个全过（契约 41 / 应用 166 / 执行主机 31）

# 改了 XAML 或界面 ViewModel：绑定回归 + 结构探针，两个判据都要是 0
publish\app\BaiWindowsTools.App.exe --ui-selfcheck   # 报告 logs\ui-selfcheck.log，找 [binding-errors] count=0 与 [probe-failures] count=0

# 改了 PowerShell 引擎：11 套测试全跑
foreach ($t in 'JournalRoundTrip','OperationHandlers','TransactionJournal','Preflight','EngineApi',
               'EngineExec','RestorePoint','Reversibility','InteractiveOptions','TransactionRollback','HandlerRollback') {
    powershell -NoProfile -ExecutionPolicy Bypass -File "tests\$t.Tests.ps1"
}

# 任何影响运行产物的改动（含界面）：重新打包
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

**改了界面必须重新打包**：安装包里是发布产物（`publish/app`、`publish/engine`、`config/`），手动 `dotnet publish` 容易漏资产，`build-installer.ps1` 带断言会拦住。

## 改界面之前：先出 HTML 效果图（第 15 轮起）

**不要直接改 XAML。** 先在 `mockups/` 写一份自包含的 HTML 效果图，**自己用浏览器渲染截图检查一遍**
（本环境的浏览器自动化可用：`control-browser` skill + 本机 IAB；`goto` 不支持 `file:`，要起本地静态服务），
把「文字被裁 / 溢出 / 图标没渲染 / 列数不对」这类问题先修掉，再把链接交给用户确认。确认后才动 XAML。

为什么：这个仓库的界面循环原本是 `改 XAML → 打包 → 用户跑起来看 → 再改`，而 agent 看不见界面，等于盲改；
一轮视觉反馈的代价是一整次构建 + 安装包。详见 `mockups/README.md`。

## 验证做不到什么（不要过度自信）

- **本环境的截图通道不可用**（截屏只返回元数据、没有图像）。
  `--ui-selfcheck` 能证明「绑定都能解析」、几项结构探针正常（调色板是否换到了活动元素上、自绘滚动条的滑块几何、等宽字体是否真的应用、模块卡片网格实测几列以及内容有没有超出定高卡片）、以及**页面上出现了哪些文字**；但它**发现不了视觉回归**：错位、溢出（探针只覆盖卡片那一处）、对比度不足、被裁掉的文字、配色好不好看，它都看不出来。
- 因此**不要自行判定「界面看起来没问题」**。凡是"好不好看 / 有没有错位"的结论，明确说清这是你无法验证的部分，交给用户本人看。**深色模式尤其如此：两套配色都只有用户能判定。**
- 反过来也别浪费它的文本清单：**「绑定没错但内容错了」的缺陷只能靠它发现**（例如自绘 `ListViewItem` 用错呈现器时，整行会渲染成对象的 `ToString()`）。改完 XAML 扫一眼对应页面的文本。

## 诊断命令的副作用（别误当成只读）

| 命令 | 副作用 |
|---|---|
| `BaiWindowsTools.App.exe --ui-selfcheck` | 只读，安全 |
| `... --engine-check` | 只读，安全（runas 一次；本机 UAC 已设为静默提权） |
| `... --engine-cycle <模块>` | **真的** Apply 再 Rollback 该模块：会改系统状态、写账本 |
| `... --engine-rollback-all` | **真的**回滚账本里所有未还原事务 |
| `toolkit.ps1 -Validate` | 只读预检，安全 |
| `toolkit.ps1 -PruneReverted` | 只删账本中已还原的记录，不改系统（先备份） |

真机逐值核验（会真实 apply+rollback 并比对每个值）：`tests\HandlerRoundTrip.Verify.ps1 -ModuleId <模块>`。

## 文档地图

| 文件 | 内容 |
|---|---|
| **`START-HERE.md`** | **新会话的唯一入口**：当前任务、不可触碰清单、验证命令、以及「每轮结束必须更新它」的规则。开新会话时让 agent 先读这份。 |
| `AGENTS.md` | 本文件：所有 agent 都要遵守的硬规则 |
| `UI-HANDOFF.md` | **做界面美化就读这份**：可改/不可改的边界、界面现状清单、遗留的呈现问题、验证方法 |
| `HANDOFF.md` | 引擎与项目当前状态、已修缺陷、已知边界、完整坑位清单、剩余工作（谁做/触发条件/影响） |
| `README.md` | 面向使用者的功能说明与设计取舍 |
| `THIRD_PARTY_NOTICES.md` | 参考的外部项目与许可声明 |

## 每轮工作结束必须更新 `START-HERE.md`

**任何一轮工作（agent 或用户）结束时，都要更新 `START-HERE.md`**：改「最后更新」那行（日期 + 一句话本轮做了什么）、跟着换「当前任务」一节。

同时确认本轮改动涉及的文档已同步：**界面 → `UI-HANDOFF.md`；引擎与目录 → `HANDOFF.md`**（模块数、测试数、预检数字只在它们里面维护，`START-HERE.md` 不复制数字）。

这条规则是踩出来的：`UI-HANDOFF.md` 里「预设页没有执行入口」这句，在第 11 轮加上「应用此预设」按钮之后仍然留着，下一个会话很可能把那个功能当成多余的删掉。
