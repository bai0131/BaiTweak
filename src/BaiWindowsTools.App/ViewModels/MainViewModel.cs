using System.Text.Json;
using System.Collections.ObjectModel;
using System.Windows.Input;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>One entry in the left navigation.</summary>
public sealed class NavPage
{
    public NavPage(string id, string title, string glyph, ViewModelBase page)
    {
        Id = id;
        Title = title;
        Glyph = glyph;
        Page = page;
    }

    public string Id { get; }

    public string Title { get; }

    public string Glyph { get; }

    public ViewModelBase Page { get; }

    public override string ToString() => Title;
}

/// <summary>
/// Shell view model: owns the left navigation, the non-fatal error banner, the loading
/// indicator and the initial (read-only) data load.
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    private readonly AppDataService _dataService;
    private readonly Services.EngineApiClient _engineClient;
    private readonly ModuleExecutionCoordinator _execution;
    private readonly Services.ThemeManager _theme;
    private readonly UiPreferencesStore _preferences;

    /// <summary>Modules of the loaded catalog, used to resolve a profile into a batch plan.</summary>
    private IReadOnlyList<CatalogModule> _catalogModules = [];

    private string _errorText = string.Empty;
    private bool _hasError;
    private bool _isLoading;
    private bool _isSidebarCollapsed;
    private NavPage? _selectedPage;
    private Task? _initializeTask;

    public MainViewModel(
        AppDataService dataService,
        string appVersion,
        Func<ExecutionConfirmationRequest, bool>? confirm = null,
        Services.ThemeManager? theme = null)
        : base(message => ReportShellError(message))
    {
        _dataService = dataService;
        _preferences = new UiPreferencesStore(dataService.Root.UiPreferencesPath);
        // 不传主题管理器时（单元测试）自建一个：没有 Application 时它只更新状态、不动资源，
        // 偏好路径也落在该 ContentRoot 内，不会碰到用户真实的 ui.json。
        _theme = theme ?? new Services.ThemeManager(new UiPreferencesStore(dataService.Root.UiPreferencesPath));
        _engineClient = new Services.EngineApiClient(dataService.Root);
        _execution = new ModuleExecutionCoordinator(
            dataService.Root,
            confirm ?? (_ => false));
        AppVersion = appVersion;
        DismissErrorCommand = new RelayCommand(() =>
        {
            ErrorText = string.Empty;
            HasError = false;
        });
        RefreshLiveStatusCommand = new AsyncRelayCommand(RefreshLiveStatusAsync);
        ApplySelectedCommand = new AsyncRelayCommand(ApplySelectedAsync);
        RollbackSelectedCommand = new AsyncRelayCommand(RollbackSelectedAsync);
        ToggleThemeCommand = new RelayCommand(_theme.ToggleLightDark);
        ToggleSidebarCommand = new RelayCommand(ToggleSidebar);

        // 主题一变，外壳上的图标与提示要跟着重算（设置页自己订阅了 Changed）。
        _theme.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(ThemeGlyph));
            OnPropertyChanged(nameof(ThemeTooltip));
        };

        Overview = new OverviewViewModel();
        Modules = new ModulesViewModel();
        // 自定义页与优化页走同一条执行链路（提权执行服务 + 事务账本），只是控件形态不同。
        Customize = new CustomizeViewModel(ApplyCustomizeRowAsync, RollbackCustomizeRowAsync);
        Profiles = new ProfilesViewModel(ApplyProfileAsync);
        // 历史页的批量回滚交给执行协调器（提权执行服务），完成后刷新实时状态与历史。
        History = new HistoryViewModel(async ids =>
        {
            TransactionRollbackOutcome outcome = await _execution.RollbackTransactionsAsync(ids).ConfigureAwait(true);
            if (outcome.Ok)
            {
                await RefreshLiveStatusAsync().ConfigureAwait(true);
                await RefreshExecutionHistoryAsync().ConfigureAwait(true);
            }

            return outcome;
        });
        // 预检数据仍然要读：模块页与自定义页在实时查询不可用时会回落到预检快照，
        // 设置页的「导出脱敏报告」也用它。只是不再有独立的「兼容性预检」页面。
        Settings = new SettingsViewModel(dataService.Root, appVersion, ReportShellError, _theme);
        // The shell footer shows the same engine state as the overview card; keep them in sync.
        Overview.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(OverviewViewModel.EngineStatus)
                or nameof(OverviewViewModel.EngineStatusDetail))
            {
                OnPropertyChanged(nameof(EngineStatus));
                OnPropertyChanged(nameof(EngineStatusDetail));
            }

            if (args.PropertyName is nameof(OverviewViewModel.EngineConnected))
            {
                OnPropertyChanged(nameof(EngineConnected));
            }
        };

        Pages =
        [
            new NavPage("overview", "概览", "\uE80F", Overview),
            new NavPage("modules", "优化模块", "\uE71D", Modules),
            new NavPage("customize", "系统自定义", "\uE790", Customize),
            new NavPage("profiles", "配置预设", "\uE74E", Profiles),
            new NavPage("history", "历史与回滚", "\uE81C", History),
            new NavPage("settings", "日志与设置", "\uE713", Settings),
        ];
        _selectedPage = Pages[0];
    }

    private static void ReportShellError(string message) => ShellErrorRaised?.Invoke(message);

    /// <summary>Routed to the owning <see cref="MainViewModel"/> instance as soon as it is constructed.</summary>
    private static event Action<string>? ShellErrorRaised;

    public string AppVersion { get; }

    public ObservableCollection<NavPage> Pages { get; }

    public NavPage? SelectedPage
    {
        get => _selectedPage;
        set => SetProperty(ref _selectedPage, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set => SetProperty(ref _errorText, value);
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>
    /// Shell-level engine state text. Delegates to the overview page so the navigation footer and
    /// the overview card can never disagree about whether live status was read.
    /// </summary>
    public string EngineStatus => Overview.EngineStatus;

    public string EngineStatusDetail => Overview.EngineStatusDetail;

    /// <summary>外壳状态点的颜色依据；文案由 <see cref="EngineStatus"/> 承担，颜色只是辅助。</summary>
    public bool EngineConnected => Overview.EngineConnected;

    /// <summary>主题选择与持久化（设置页的三段选择器与外壳的快捷按钮共用它）。</summary>
    public Services.ThemeManager Theme => _theme;

    public ICommand DismissErrorCommand { get; }

    /// <summary>外壳底部那个方形按钮：浅色↔深色互切（「跟随系统」时切到当前的反面）。</summary>
    public ICommand ToggleThemeCommand { get; }

    /// <summary>标题栏左上角的按钮：收起 / 展开左侧导航。</summary>
    public ICommand ToggleSidebarCommand { get; }

    /// <summary>
    /// 侧栏是否收起（收起后只留图标）。选择会写进界面偏好文件，下次启动保持原样。
    /// </summary>
    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        private set
        {
            if (SetProperty(ref _isSidebarCollapsed, value))
            {
                OnPropertyChanged(nameof(SidebarToggleGlyph));
                OnPropertyChanged(nameof(SidebarToggleTooltip));
            }
        }
    }

    /// <summary>收起时显示「展开」的箭头，展开时显示「收起」的菜单图标。</summary>
    public string SidebarToggleGlyph => _isSidebarCollapsed ? "\uE76C" : "\uE700";

    public string SidebarToggleTooltip => _isSidebarCollapsed ? "展开侧栏" : "收起侧栏";

    private void ToggleSidebar()
    {
        bool next = !IsSidebarCollapsed;
        if (!_preferences.TrySaveSidebarCollapsed(next, out string? error))
        {
            // 写不进去也要能切：只是这次选择留不到下次启动，如实说一声。
            ShowError("侧栏状态无法保存：" + error);
        }

        IsSidebarCollapsed = next;
    }

    /// <summary>启动时读回上次的侧栏状态。读失败时保持展开（更安全的默认值）。</summary>
    private void RestoreSidebarState()
    {
        IsSidebarCollapsed = _preferences.LoadSidebarCollapsed();
        if (_preferences.LoadWarning is { Length: > 0 } warning)
        {
            ShowError("界面偏好读取失败：" + warning);
        }
    }

    /// <summary>深色时显示太阳（点了回浅色），浅色时显示月亮。</summary>
    public string ThemeGlyph => _theme.IsDark ? "\uE706" : "\uE708";

    public string ThemeTooltip => _theme.IsDark ? "切换到浅色主题" : "切换到深色主题";

    /// <summary>Re-runs the read-only engine queries (never modifies the system).</summary>
    public ICommand RefreshLiveStatusCommand { get; }

    /// <summary>Execution coordinator shared by the module page (apply/rollback/progress).</summary>
    public ModuleExecutionCoordinator Execution => _execution;

    /// <summary>Applies the module selected on the module page, after explicit confirmation.</summary>
    public ICommand ApplySelectedCommand { get; private set; } = null!;

    /// <summary>Rolls back the module selected on the module page from the transaction journal.</summary>
    public ICommand RollbackSelectedCommand { get; private set; } = null!;

    public OverviewViewModel Overview { get; }

    public ModulesViewModel Modules { get; }

    /// <summary>「系统自定义」页：非优化类模块，设置风分组行。</summary>
    public CustomizeViewModel Customize { get; }

    public ProfilesViewModel Profiles { get; }

    public HistoryViewModel History { get; }

    public SettingsViewModel Settings { get; }

    public void ShowError(string message)
    {
        ErrorText = string.IsNullOrWhiteSpace(ErrorText) ? message : ErrorText + " ｜ " + message;
        HasError = true;
    }

    /// <summary>
    /// Initial load: catalog, profiles, preflight report and journal, followed by the read-only
    /// engine queries.
    /// <para>
    /// Idempotent on purpose: the shell window triggers this from its Loaded handler, while
    /// automation and tests may call it directly. Without the guard a second concurrent run would
    /// re-initialize the pages from files and discard fresher live state.
    /// </para>
    /// </summary>
    public Task InitializeAsync() => _initializeTask ??= InitializeCoreAsync();

    /// <summary>True once the initial load (including live status) has completed.</summary>
    public bool IsInitialized => _initializeTask is { IsCompleted: true };

    private async Task InitializeCoreAsync()
    {
        IsLoading = true;
        try
        {
            ErrorText = string.Empty;
            HasError = false;

            ShellErrorRaised = ShowError;

            RestoreSidebarState();

            CatalogLoadResult catalog = await _dataService.LoadCatalogAsync().ConfigureAwait(true);
            PreflightLoadResult preflight = await _dataService.LoadPreflightAsync().ConfigureAwait(true);
            JournalLoadResult journal = await _dataService.LoadJournalAsync().ConfigureAwait(true);

            Overview.Initialize(catalog, journal.Data);
            Modules.Initialize(catalog, preflight.Report);
            Customize.Initialize(catalog, preflight.Report);
            _catalogModules = catalog.Modules?.Modules ?? [];
            Profiles.Initialize(catalog);
            History.Initialize(journal.Data);
            Settings.Initialize(catalog);

            // 预检报告交给设置页：导出脱敏报告的能力原来长在已删除的预检页上。
            Settings.AttachPreflightReport(preflight.Report, catalog.Modules?.CatalogVersion);

            foreach (string warning in catalog.Warnings)
            {
                ShowError(warning);
            }

            if (preflight.Warning is not null)
            {
                ShowError(preflight.Warning);
            }

            if (journal.Warning is not null)
            {
                ShowError(journal.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown during load; nothing to do.
        }
        catch (Exception exception)
        {
            ShowError("初始化加载失败：" + exception.Message);
        }
        finally
        {
            IsLoading = false;
        }

        // Live status is a separate, non-fatal step: a failure here degrades to the file snapshot.
        await RefreshLiveStatusAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Runs the read-only engine queries with the caller's privileges. Executed outside the loading
    /// indicator so a slow query never blocks the initial render.
    /// </summary>
    public async Task RefreshLiveStatusAsync()
    {
        // 本机配置的采集与引擎查询互不依赖，一起跑；它自己吞异常并如实上报，不会拖垮这里。
        Task systemInfoTask = Overview.RefreshSystemInfoAsync();

        if (!_engineClient.IsAvailable)
        {
            Overview.ApplyLiveStatus(null);
            ShowError($"未找到引擎只读接口，实时状态不可用：{_engineClient.ScriptPath}");
            await systemInfoTask.ConfigureAwait(true);
            return;
        }

        try
        {
            Services.EngineQueryResult<IReadOnlyDictionary<string, JsonElement>> status =
                await _engineClient.GetStatusAsync().ConfigureAwait(true);

            Overview.ApplyLiveStatus(status);

            if (status.Ok)
            {
                IReadOnlyDictionary<string, Services.ModuleLiveState> liveStates =
                    Services.EngineApiClient.ParseModuleStates(status.Value!);
                Modules.ApplyLiveStatus(liveStates);
                Customize.ApplyLiveStatus(liveStates);
            }
            else if (!string.IsNullOrEmpty(status.Error))
            {
                ShowError(status.Error);
            }

            // Additional read-only queries; failures only degrade the corresponding counters.
            Overview.ApplyDnsAdapters(await _engineClient.GetDnsAdaptersAsync().ConfigureAwait(true));
            Overview.ApplyAppxCandidates(await _engineClient.GetAppxCandidatesAsync().ConfigureAwait(true));
        }
        catch (Exception exception)
        {
            ShowError("实时状态查询失败：" + exception.Message);
        }

        await systemInfoTask.ConfigureAwait(true);
    }

    /// <summary>
    /// Applies the selected module, then re-reads live status so the list reflects the new state.
    /// Refusal reasons (locked / interactive-only / host missing) are surfaced on the page instead of
    /// being silently ignored.
    /// </summary>
    private async Task ApplySelectedAsync()
    {
        ModuleRow? row = Modules.SelectedModule;
        if (row is null)
        {
            ShowError("请先在模块列表中选择一个模块。");
            return;
        }

        if (await _execution.ApplyModuleAsync(row).ConfigureAwait(true))
        {
            await RefreshLiveStatusAsync().ConfigureAwait(true);
            await RefreshExecutionHistoryAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Applies every module of a profile in one request, then refreshes live status and history.
    /// The page shows the per-module result and names the modules that were skipped, so a partial
    /// batch can never look like a full one.
    /// </summary>
    private async Task<bool> ApplyProfileAsync(ProfileRow profile)
    {
        IReadOnlyList<CatalogModule> catalogModules = _catalogModules;
        bool ok = await _execution.ApplyProfileAsync(profile.Profile, catalogModules).ConfigureAwait(true);
        Profiles.ReportApplyResult(_execution.LastResultText, failed: !ok);
        if (ok)
        {
            await RefreshLiveStatusAsync().ConfigureAwait(true);
            await RefreshExecutionHistoryAsync().ConfigureAwait(true);
        }

        return ok;
    }

    /// <summary>
    /// 自定义页的一行：应用后刷新实时状态与历史，让开关回到真实状态。
    /// 返回结果文本，由页面如实显示（成功与失败都显示）。
    /// </summary>
    private async Task<SettingsRowOutcome> ApplyCustomizeRowAsync(ModuleRow row)
    {
        bool ok = await _execution.ApplyModuleAsync(row).ConfigureAwait(true);
        if (ok)
        {
            await RefreshLiveStatusAsync().ConfigureAwait(true);
            await RefreshExecutionHistoryAsync().ConfigureAwait(true);
        }

        return new SettingsRowOutcome(ok, _execution.LastResultText);
    }

    /// <summary>自定义页的一行：回滚后同样刷新实时状态与历史。</summary>
    private async Task<SettingsRowOutcome> RollbackCustomizeRowAsync(ModuleRow row)
    {
        bool ok = await _execution.RollbackModuleAsync(row).ConfigureAwait(true);
        if (ok)
        {
            await RefreshLiveStatusAsync().ConfigureAwait(true);
            await RefreshExecutionHistoryAsync().ConfigureAwait(true);
        }

        return new SettingsRowOutcome(ok, _execution.LastResultText);
    }

    /// <summary>Rolls back the selected module from the transaction journal.</summary>
    private async Task RollbackSelectedAsync()
    {
        ModuleRow? row = Modules.SelectedModule;
        if (row is null)
        {
            ShowError("请先在模块列表中选择一个模块。");
            return;
        }

        if (await _execution.RollbackModuleAsync(row).ConfigureAwait(true))
        {
            await RefreshLiveStatusAsync().ConfigureAwait(true);
            await RefreshExecutionHistoryAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Re-reads the journal so the history page reflects the transactions just created.</summary>
    private async Task RefreshExecutionHistoryAsync()
    {
        JournalLoadResult journal = await _dataService.LoadJournalAsync().ConfigureAwait(true);
        History.Initialize(journal.Data);
        if (journal.Warning is not null)
        {
            ShowError(journal.Warning);
        }
    }
}
