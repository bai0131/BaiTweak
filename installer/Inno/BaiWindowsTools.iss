; BaiWindowsTools Inno Setup 脚本
; 首版采用传统 EXE 安装方式（不使用 MSIX），便于控制 UAC、ProgramData 状态与升级保留。
; 编译： ISCC.exe installer\Inno\BaiWindowsTools.iss

#define MyAppName "BaiWindowsTools"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "BaiWindowsTools"
#define MyAppExeName "BaiWindowsTools.App.exe"
#define MyEngineExeName "BaiWindowsTools.EngineHost.exe"
#define StageDir "..\..\publish\stage"

[Setup]
AppId={{8E31C2F4-5B7A-4C9D-9E21-7A5F3C6B0D42}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=..\..\publish\installer
OutputBaseFilename={#MyAppName}-{#MyAppVersion}-x64-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; 安装到 Program Files 需要管理员；应用本身以 asInvoker 运行，只有执行服务会请求提权。
; 允许通过命令行 /CURRENTUSER 或对话框选择“仅为我安装”，便于无管理员权限的用户与非交互验收测试。
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
UninstallDisplayName={#MyAppName} 系统优化工具箱
UninstallDisplayIcon={app}\{#MyAppExeName}
; 未签名测试包：正式发布前需要补齐代码签名（配置 SignTool 后在此处引用）。

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"; Flags: unchecked
Name: "cli"; Description: "同时安装命令行版本 (Start.bat / toolkit.ps1)"; GroupDescription: "附加任务:"; Flags: checkedonce

[Files]
; 主程序与自包含 .NET 运行时
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "logs\*,state\*,Start.bat,toolkit.ps1,lib\*,config\*,tests\*,engine\*"
; 执行服务（需要管理员权限的独立进程）
Source: "{#StageDir}\engine\*"; DestDir: "{app}\engine"; Flags: ignoreversion recursesubdirs createallsubdirs
; 只读的引擎、目录与脚本（安装目录中的配置视为受信任的可执行输入）
Source: "{#StageDir}\config\*"; DestDir: "{app}\config"; Flags: ignoreversion
; 电源计划 .pow：上面那行不递归，必须单独列出，否则用户点「电源计划：AMD 专用」时会找不到文件
Source: "{#StageDir}\config\powerplans\*"; DestDir: "{app}\config\powerplans"; Flags: ignoreversion
Source: "{#StageDir}\lib\*"; DestDir: "{app}\lib"; Flags: ignoreversion
Source: "{#StageDir}\toolkit.ps1"; DestDir: "{app}"; Flags: ignoreversion; Tasks: cli
Source: "{#StageDir}\Start.bat"; DestDir: "{app}"; Flags: ignoreversion; Tasks: cli
Source: "{#StageDir}\tests\*"; DestDir: "{app}\tests"; Flags: ignoreversion

[Dirs]
; 安装目录只放只读内容；可变数据（回滚账本、日志）位于安装目录之外，
; 因此卸载进程永远不会碰到它们。
; 机器级状态目录：管理员安装时预创建并授予 Users 修改权限，便于提权的执行服务写入。
Name: "{commonappdata}\{#MyAppName}\State"; Permissions: users-modify
Name: "{commonappdata}\{#MyAppName}\Logs"; Permissions: users-modify

[Icons]
Name: "{group}\{#MyAppName} 系统优化工具箱"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 这里刻意保持为空：回滚账本与日志位于安装目录之外（见 [Dirs]），
; 卸载不会删除任何回滚历史，也不会弹出询问窗口。
