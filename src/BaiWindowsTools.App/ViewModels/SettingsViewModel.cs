using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>
/// Logs &amp; settings page. It reports where data lives, can open those directories, and owns the
/// one preference the UI is allowed to write (the theme choice). It never edits the catalog, the
/// journal or any system setting.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly Action<string>? _reportError;
    private readonly ContentRootInfo _root;
    private readonly Services.ThemeManager _theme;
    private string _catalogVersion = string.Empty;

    public SettingsViewModel(
        ContentRootInfo root,
        string appVersion,
        Action<string>? reportError = null,
        Services.ThemeManager? theme = null)
    {
        _root = root;
        _reportError = reportError;
        _theme = theme ?? new Services.ThemeManager(new UiPreferencesStore(root.UiPreferencesPath));
        // 自己订阅主题变化：不依赖外壳是否把它接上（单测里就没有外壳）。
        _theme.Changed += (_, _) => OnThemeChanged();
        AppVersion = appVersion;
        OpenLogsCommand = new RelayCommand(() => OpenDirectory(_root.LogsDirectoryPath, "日志"), () => Directory.Exists(_root.LogsDirectoryPath));
        OpenStateCommand = new RelayCommand(() => OpenDirectory(_root.StateDirectoryPath, "状态"), () => Directory.Exists(_root.StateDirectoryPath));
        OpenRootCommand = new RelayCommand(() => OpenDirectory(_root.RootPath, "内容根"), () => Directory.Exists(_root.RootPath));
        ExportPreflightReportCommand = new RelayCommand(ExportPreflightReport, () => CanExportPreflightReport);
    }

    public string AppVersion { get; }

    public string RuntimeVersion => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;

    public string RootPath => _root.RootPath;

    public string ModulesPath => _root.ModulesPath;

    public string ProfilesPath => _root.ProfilesPath;

    public string LogsDirectoryPath => _root.LogsDirectoryPath;

    public string StateDirectoryPath => _root.StateDirectoryPath;

    public string JournalPath => _root.JournalPath;

    public bool ConfigFound => _root.FoundConfig;

    public string ConfigFoundText => _root.FoundConfig
        ? "已找到 config/modules.json"
        : "未找到 config/modules.json，界面将只显示错误提示";

    public string CatalogVersion
    {
        get => _catalogVersion;
        private set => SetProperty(ref _catalogVersion, value);
    }

    public string DataLocationModeText => _root.DataLocationMode switch
    {
        "env" => "环境变量覆盖",
        "portable" => "便携模式（安装目录内）",
        "programdata" => "机器级（%ProgramData%）",
        "localappdata" => "用户级（%LOCALAPPDATA%）",
        _ => _root.DataLocationMode,
    };

    /// <summary>
    /// 这句必须写准：本页从「只读」变成了「只写一个界面偏好」。
    /// 改动系统设置、写回滚账本这些事，本页依然一件都不做。
    /// </summary>
    public string ReadOnlyNotice => "本页不改动任何系统设置，也不写回滚账本；只把界面偏好保存到本机用户目录。";

    // ===== 外观：三段式主题选择器 =====
    // 只对 true 作出反应：RadioButton 组里另一个被选中时，WPF 会把旧的 IsChecked 设成 false，
    // 若在这里一并处理，切主题会被同一次操作里的 false 覆盖掉。

    public bool IsSystemTheme
    {
        get => _theme.Option == ThemeOption.System;
        set
        {
            if (value)
            {
                SelectTheme(ThemeOption.System);
            }
        }
    }

    public bool IsLightTheme
    {
        get => _theme.Option == ThemeOption.Light;
        set
        {
            if (value)
            {
                SelectTheme(ThemeOption.Light);
            }
        }
    }

    public bool IsDarkTheme
    {
        get => _theme.Option == ThemeOption.Dark;
        set
        {
            if (value)
            {
                SelectTheme(ThemeOption.Dark);
            }
        }
    }

    /// <summary>当前实际生效的深浅色，以及「跟随系统」的含义。</summary>
    public string ThemeEffectiveText => _theme.Option == ThemeOption.System
        ? $"当前生效：{(_theme.IsDark ? "深色" : "浅色")}（跟随 Windows 的应用深浅色设置）"
        : $"当前生效：{(_theme.IsDark ? "深色" : "浅色")}（固定，不随系统变化）";

    /// <summary>偏好文件位置：写在哪里要能查到，出问题时才好排查。</summary>
    public string ThemePathText => "偏好文件：" + _theme.PreferencesPath;

    /// <summary>主题变化后由 MainViewModel 调用，刷新三段选择器与说明文字。</summary>
    public void OnThemeChanged()
    {
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeEffectiveText));
    }

    private void SelectTheme(ThemeOption option)
    {
        // 应用与持久化都在这里；SetOption 会触发 Changed，由构造函数里的订阅刷新本页绑定。
        _theme.SetOption(option);
    }

    public ICommand OpenLogsCommand { get; }

    public ICommand OpenStateCommand { get; }

    public ICommand OpenRootCommand { get; }

    /// <summary>
    /// 导出脱敏预检报告。这个功能原本长在「兼容性预检」页上；该页按用户要求删除后搬到这里，
    /// 免得删页面连带把能力弄丢（脱敏报告是给朋友机器排查用的，预检数据本身仍在读写）。
    /// </summary>
    public ICommand ExportPreflightReportCommand { get; }

    /// <summary>没有预检报告时按钮要禁用，并如实说明原因。</summary>
    public bool CanExportPreflightReport => _preflightReport is not null;

    public string PreflightReportText => _preflightReport is null
        ? "尚无预检报告（可在命令行运行 toolkit.ps1 -Validate 生成）"
        : $"报告生成于 {_preflightReport.GeneratedAt}，共 {_preflightReport.Summary.Total} 个模块";

    /// <summary>
    /// 接上壳层读到的预检报告。搬过来的导出功能靠它，没报告时按钮禁用而不是点了才发现。
    /// </summary>
    public void AttachPreflightReport(PreflightReport? report, string? catalogVersion)
    {
        _preflightReport = report;
        _preflightCatalogVersion = catalogVersion ?? string.Empty;
        OnPropertyChanged(nameof(CanExportPreflightReport));
        OnPropertyChanged(nameof(PreflightReportText));
        // RelayCommand 靠 CommandManager.RequerySuggested 工作，这里主动让按钮的可用状态重算
        // （接上报告发生在初始化阶段，不是用户交互，不主动失效的话按钮会一直灰着）。
        CommandManager.InvalidateRequerySuggested();
    }

    private PreflightReport? _preflightReport;
    private string _preflightCatalogVersion = string.Empty;

    private void ExportPreflightReport()
    {
        if (_preflightReport is null)
        {
            _reportError?.Invoke("没有可导出的预检报告。");
            return;
        }

        Microsoft.Win32.SaveFileDialog dialog = new()
        {
            Title = "导出脱敏预检报告",
            FileName = $"bai-windows-tools-preflight-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = ".json",
            AddExtension = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            string json = RedactedReportWriter.BuildJson(_preflightReport, _preflightCatalogVersion, DateTimeOffset.Now);
            File.WriteAllText(dialog.FileName, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _reportError?.Invoke("导出预检报告失败：" + exception.Message);
        }
    }

    public void Initialize(CatalogLoadResult catalog)
    {
        CatalogVersion = catalog.Modules?.CatalogVersion ?? "未知";
    }

    private void OpenDirectory(string path, string label)
    {
        if (!Directory.Exists(path))
        {
            _reportError?.Invoke($"{label}目录不存在：{path}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _reportError?.Invoke($"无法打开{label}目录：{exception.Message}");
        }
    }
}
