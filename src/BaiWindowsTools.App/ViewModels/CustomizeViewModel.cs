using System.Collections.ObjectModel;
using System.Windows.Input;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>一次设置项操作的结果：是否成功，以及要显示给用户的那句话。</summary>
public readonly record struct SettingsRowOutcome(bool Ok, string Text);

/// <summary>
/// 自定义页里的一行设置项。
/// <para>
/// 控件形态由目录里的 <see cref="ModuleNature"/> 决定：<c>customize</c> / <c>capability</c> 是设置项（开关），
/// <c>tool</c> 是动作或只读检查（按钮）。<b>开关不是双向绑定的</b> —— 它的开合完全由真实状态推导，
/// 点击只是发起一次执行；执行成功、状态刷新后开关才跟着变。这样就不会出现"界面先翻过去、其实失败了"
/// 这种谎报，部分应用与已锁定也表达得出来。
/// </para>
/// </summary>
public sealed class SettingsRow : ObservableObject
{
    private readonly Func<SettingsRow, Task> _run;
    private ModuleRow _module;

    public SettingsRow(ModuleRow module, Func<SettingsRow, Task> run)
    {
        _module = module;
        _run = run;
        RunCommand = new AsyncRelayCommand(() => _run(this), () => CanRun);
    }

    /// <summary>这一行的执行入口（开关点击 / 按钮点击都走它）。</summary>
    public ICommand RunCommand { get; }

    public ModuleRow Module => _module;

    public string Id => _module.Id;

    public string Name => _module.Name;

    public string Description => _module.Description;

    public string StatusText => _module.StatusText;

    public bool IsLocked => _module.IsLocked;

    /// <summary>设置项（开关）还是动作项（按钮）。工具类与只读类都是按钮。</summary>
    public bool IsSwitch => _module.Module.Nature is ModuleNature.Customize or ModuleNature.Capability
        && !_module.Module.ReadOnly;

    public bool IsOn => string.Equals(StatusText, "已应用", StringComparison.Ordinal);

    public bool IsPartial => string.Equals(StatusText, "部分应用", StringComparison.Ordinal);

    /// <summary>按钮型那一行显示什么字。</summary>
    public string ActionText => _module.Module.ReadOnly
        ? "运行"
        : IsOn || IsPartial
            ? "回滚"
            : "执行";

    /// <summary>
    /// 按钮型那一行要不要显示按钮。锁定行<b>不显示按钮</b> —— 状态文字已经写了「已锁定」，
    /// 再给一个写着「已锁定」的按钮是重复，而且那按钮点了也没用。说明文字会讲清为什么不能动。
    /// </summary>
    public bool ShowActionButton => !IsSwitch && CanRun;

    /// <summary>按钮型那一行用的是不是「回滚」（用于给它换个不那么抢眼的样式）。</summary>
    public bool ActionIsRollback => !IsLocked && !_module.Module.ReadOnly && (IsOn || IsPartial);

    public bool CanRun => !IsLocked;

    /// <summary>
    /// 副标题之外还要补一句的情形（锁定 / 部分应用）。
    /// <para>
    /// 刻意没有「需重启资源管理器」这一条：目录里 22 个 needsExplorerRestart 模块的说明
    /// <b>全部已经写明</b>「应用后需重启资源管理器生效」，再补一句就是重复（实测过）。
    /// 卡片那边空间小，才用一个 ⟳ 图标代替文字。
    /// </para>
    /// </summary>
    public string Note => IsLocked
        ? _module.ExecuteBlockedReason
        : IsPartial
            ? "部分应用：该模块有操作没生效，可回滚后重试。"
            : string.Empty;

    public bool HasNote => Note.Length > 0;

    /// <summary>补的那句要不要用警示色（锁定与部分应用才用）。</summary>
    public bool NoteIsWarning => IsLocked || IsPartial;

    private bool _isLastInGroup;

    /// <summary>组内最后一行不画分隔线（否则与卡片底边叠成一条粗线）。</summary>
    public bool IsLastInGroup
    {
        get => _isLastInGroup;
        internal set
        {
            if (SetProperty(ref _isLastInGroup, value))
            {
                OnPropertyChanged(nameof(ShowSeparator));
            }
        }
    }

    public bool ShowSeparator => !_isLastInGroup;

    /// <summary>引擎实时状态刷新后换到新的行实例，并刷新所有派生属性。</summary>
    internal void UpdateModule(ModuleRow module)
    {
        _module = module;
        OnPropertyChanged(nameof(Module));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsPartial));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(ShowActionButton));
        OnPropertyChanged(nameof(ActionIsRollback));
        OnPropertyChanged(nameof(CanRun));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(HasNote));
        OnPropertyChanged(nameof(NoteIsWarning));
        (RunCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }
}

/// <summary>自定义页上的一组设置项。</summary>
public sealed class SettingsGroupSection
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Glyph { get; init; }

    public required IReadOnlyList<SettingsRow> Rows { get; init; }
}

/// <summary>
/// 「系统自定义」页：把目录里非 <see cref="ModuleNature.Optimize"/> 的模块按 <c>settingsGroups</c>
/// 分组，做成 Windows 设置那种「分组 + 一行一个设置项 + 右侧控件」。
/// <para>
/// 执行链路与优化页完全相同：走 <see cref="ModuleExecutionCoordinator"/>（提权执行服务 + 事务账本），
/// 这里只负责把结果如实反映到开关上。
/// </para>
/// </summary>
public sealed class CustomizeViewModel : ViewModelBase
{
    private readonly Func<ModuleRow, Task<SettingsRowOutcome>> _apply;
    private readonly Func<ModuleRow, Task<SettingsRowOutcome>> _rollback;
    private readonly List<SettingsRow> _allRows = [];

    private string _summary = string.Empty;
    private string _statusText = string.Empty;
    private bool _statusFailed;
    private bool _isBusy;

    public CustomizeViewModel(
        Func<ModuleRow, Task<SettingsRowOutcome>> apply,
        Func<ModuleRow, Task<SettingsRowOutcome>> rollback)
    {
        _apply = apply;
        _rollback = rollback;
    }

    public ObservableCollection<SettingsGroupSection> Groups { get; } = [];

    public bool HasGroups => Groups.Count > 0;

    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    /// <summary>最近一次操作的结果文本（成功与失败都会显示，不静默吞掉）。</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => _statusText.Length > 0;

    public bool StatusFailed
    {
        get => _statusFailed;
        private set => SetProperty(ref _statusFailed, value);
    }

    /// <summary>执行期间禁用所有控件，避免同时提交两次。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>
    /// 分组图标的字形在这里写死：分组名是目录里的数据，图标是呈现，不该混进目录。
    /// 未登记的分组回落成一个中性图标，不会因为目录新增分组就报错。
    /// </summary>
    private static string GlyphFor(string groupId) => groupId switch
    {
        "taskbar" => "\uE7C4",
        "explorer" => "\uE8B7",
        "desktop" => "\uE8FC",
        "windows" => "\uE7F4",
        "theme" => "\uEA8F",
        "input" => "\uE765",
        "sysdisplay" => "\uE7F8",
        "features" => "\uE7E8",
        "maintenance" => "\uE90F",
        _ => "\uE713",
    };

    public void Initialize(CatalogLoadResult catalog, PreflightReport? preflight)
    {
        _allRows.Clear();
        Groups.Clear();
        StatusText = string.Empty;
        StatusFailed = false;

        ModuleCatalogDocument? document = catalog.Modules;
        if (document is null)
        {
            Summary = "未加载到模块目录。";
            OnPropertyChanged(nameof(HasGroups));
            return;
        }

        Dictionary<string, ModuleRow> byId = new(StringComparer.OrdinalIgnoreCase);
        foreach (ModuleRow row in ModuleRowFactory.CreateRows(catalog, preflight))
        {
            // 只有优化类是卡片页的，其余全部进这一页。
            if (row.Module.Nature == ModuleNature.Optimize)
            {
                continue;
            }

            byId[row.Id] = row;
        }

        int placed = 0;
        foreach (CatalogSettingsGroup group in document.SettingsGroups)
        {
            List<SettingsRow> rows = [];
            foreach (string moduleId in group.Modules)
            {
                if (!byId.Remove(moduleId, out ModuleRow? row))
                {
                    // 目录里写了不存在的模块 ID：不静默跳过，计入未分组，最后如实说明。
                    continue;
                }

                SettingsRow settingsRow = new(row, RunRowAsync);
                _allRows.Add(settingsRow);
                rows.Add(settingsRow);
                placed++;
            }

            if (rows.Count > 0)
            {
                rows[^1].IsLastInGroup = true;
                Groups.Add(new SettingsGroupSection
                {
                    Id = group.Id,
                    Name = group.Name,
                    Glyph = GlyphFor(group.Id),
                    Rows = rows,
                });
            }
        }

        int ungrouped = byId.Count;
        Summary = ungrouped == 0
            ? $"共 {placed} 项：外观与使用手感、系统功能开关、维护与工具。写操作同样经提权执行服务完成，并写入回滚账本。"
            : $"共 {placed} 项，另有 {ungrouped} 项在目录里没有归组（{string.Join("、", byId.Keys.Order(StringComparer.Ordinal))}）。";

        OnPropertyChanged(nameof(HasGroups));
    }

    /// <summary>引擎实时状态刷新：按 id 换到新的行实例，开关与状态文字跟着重算。</summary>
    public void ApplyLiveStatus(IReadOnlyDictionary<string, Services.ModuleLiveState> liveStates)
    {
        if (liveStates.Count == 0)
        {
            return;
        }

        foreach (SettingsRow row in _allRows)
        {
            if (!liveStates.TryGetValue(row.Id, out Services.ModuleLiveState? live) ||
                string.IsNullOrEmpty(live.Status))
            {
                continue;
            }

            row.UpdateModule(row.Module with { PreflightStatus = live.Status, HasPendingApply = live.HasPending });
        }
    }

    /// <summary>
    /// 点击一行：按当前真实状态决定是应用还是回滚，然后如实反映结果。
    /// 只读类（SFC 检查、启动项查看）永远只"运行"，不做回滚 —— 它们本来就没改过东西。
    /// </summary>
    internal async Task RunRowAsync(SettingsRow row)
    {
        if (!row.CanRun)
        {
            return;
        }

        if (IsBusy)
        {
            // 不静默忽略：用户点了但没执行，必须说清楚为什么。
            StatusFailed = false;
            StatusText = "上一个操作还没结束，请等它完成后再点。";
            return;
        }

        bool rollback = row.ActionIsRollback;
        IsBusy = true;
        StatusText = string.Empty;
        try
        {
            SettingsRowOutcome outcome = rollback
                ? await _rollback(row.Module).ConfigureAwait(true)
                : await _apply(row.Module).ConfigureAwait(true);

            StatusFailed = !outcome.Ok;
            StatusText = string.IsNullOrWhiteSpace(outcome.Text)
                ? $"{(rollback ? "回滚" : "应用")}「{row.Name}」{(outcome.Ok ? "完成。" : "失败。")}"
                : outcome.Text;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
