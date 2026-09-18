using System.Windows.Input;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>Display row for a single catalog operation (providers are not executed in this milestone).</summary>
public sealed class ModuleOperationRow
{
    public required string OperationId { get; init; }

    public required string Type { get; init; }

    public required string Target { get; init; }
}

/// <summary>Display row for one catalog module, enriched with live/preflight status and risk badges.</summary>
public sealed record ModuleRow
{
    private static readonly IReadOnlyList<string> NoBadges = [];

    public required CatalogModule Module { get; init; }

    public required IReadOnlyList<ModuleOperationRow> Operations { get; init; }

    /// <summary>Live status when available, otherwise the preflight status snapshot.</summary>
    public required string PreflightStatus { get; init; }

    /// <summary>True when the engine reports an unreverted apply for this module.</summary>
    public bool HasPendingApply { get; init; }

    public string Id => Module.Id;

    public string Name => Module.Name;

    public string CategoryId => Module.CategoryId;

    /// <summary>分类显示名（由目录的 categories 解析而来），详情页的属性行要用。</summary>
    public string CategoryName { get; init; } = string.Empty;

    public ModuleRisk Risk => Module.Risk;

    public string RiskText => CatalogDisplay.DescribeRisk(Module.Risk);

    /// <summary>卡片上的风险章文案：比 <see cref="RiskText"/> 多「风险」二字，单独看才看得懂。</summary>
    public string RiskBadgeText => RiskText + "风险";

    /// <summary>状态字形。颜色只是辅助，字形与文字承担含义（色觉异常下仍可读）。</summary>
    public string StatusGlyph => StatusText switch
    {
        "已应用" or "可用" => "\uE73E",
        "部分应用" or "可用（有警告）" => "\uE7BA",
        "已锁定" or "配置阻塞" => "\uE72E",
        _ => "\uE738",
    };

    public string Description => Module.Description ?? string.Empty;

    public string ConditionsText => CatalogDisplay.DescribeConditions(Module.Conditions);

    public bool HasConditions => ConditionsText.Length > 0;

    /// <summary>True when the catalog locks the module because it cannot be fully reverted.</summary>
    public bool IsLocked => Module.Locked || string.Equals(PreflightStatus, "Locked", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the module only performs read-only work.</summary>
    public bool IsReadOnly => Module.ReadOnly;

    public bool NeedConfirm => Module.NeedConfirm;

    /// <summary>
    /// Status label. Live engine states (Applied/NotApplied/Partial/Locked) and preflight states
    /// (Ready/ReadyWithWarnings/Unsupported/Blocked) both map to Chinese text here.
    /// </summary>
    public string StatusText => PreflightStatus switch
    {
        // 引擎实时状态
        "Applied" => "已应用",
        "NotApplied" => "未应用",
        "Partial" => "部分应用",
        "Locked" => "已锁定",
        "Unsupported" => "当前系统不支持",
        // 预检快照状态
        "Ready" => "可用",
        "ReadyWithWarnings" => "可用（有警告）",
        "Blocked" => "配置阻塞",
        _ => "未知",
    };

    public IReadOnlyList<string> Badges
    {
        get
        {
            List<string> badges = [];
            if (IsLocked)
            {
                badges.Add("已锁定");
            }

            if (HasPendingApply)
            {
                badges.Add("有未回滚记录");
            }

            if (NeedConfirm)
            {
                badges.Add("需二次确认");
            }

            if (IsReadOnly)
            {
                badges.Add("只读");
            }

            if (HasConditions)
            {
                badges.Add("有版本条件");
            }

            // 这类模块改的是 Explorer 读取的值：应用成功但界面不会立刻变，得重启资源管理器。
            // 以前这句只出现在应用后的结果文本里，做成徽标才找得到。
            if (Module.NeedsExplorerRestart)
            {
                badges.Add("需重启资源管理器");
            }

            return badges.Count == 0 ? NoBadges : badges;
        }
    }

    /// <summary>
    /// True when the execution service can act on this module. Locked modules never can; interactive
    /// modules need their dedicated option dialog, which is not implemented yet, so they stay blocked.
    /// </summary>
    /// <summary>交互式模块同样可以执行：应用前会先弹出选择对话框。</summary>
    public bool CanExecuteInteractive => CanExecute;

    /// <summary>True when the module's providers need user-supplied options (DNS servers, AppX selection).</summary>
    public bool RequiresInteractiveOptions { get; init; }

    public bool CanExecute => !IsLocked;

    public bool CanRollback => !IsLocked;

    public string ExecuteBlockedReason => IsLocked
        ? "该功能无法保证完全可逆，执行引擎按设计拒绝运行。"
        : RequiresInteractiveOptions
            ? "点击应用后会先让你选择具体对象（DNS 网卡与提供商 / 要限制的应用），确认后才执行。"
            : "执行将请求管理员权限，并按事务账本记录原始状态以便随时回滚。";
}

/// <summary>Category filter entry; "全部" is represented by an empty <see cref="Id"/>.</summary>
public sealed class CategoryFilterItem
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required int Count { get; init; }

    public string Display => Count > 0 ? $"{Name}（{Count}）" : Name;
}

/// <summary>
/// 把目录里的模块变成界面行。优化页与自定义页共用这一段，避免两处各写一遍、日后改一处漏一处。
/// </summary>
internal static class ModuleRowFactory
{
    public static List<ModuleRow> CreateRows(CatalogLoadResult catalog, PreflightReport? preflight)
    {
        Dictionary<string, string> statusById = new(StringComparer.OrdinalIgnoreCase);
        if (preflight is not null)
        {
            foreach (PreflightModule module in preflight.Modules)
            {
                statusById[module.Id] = module.Status;
            }
        }

        List<ModuleRow> rows = [];
        ModuleCatalogDocument? document = catalog.Modules;
        if (document is null)
        {
            return rows;
        }

        Dictionary<string, string> categoryNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (CatalogCategory category in document.Categories)
        {
            categoryNames[category.Id] = category.Name;
        }

        foreach (CatalogModule module in document.Modules)
        {
            rows.Add(new ModuleRow
            {
                Module = module,
                CategoryName = categoryNames.TryGetValue(module.CategoryId, out string? categoryName) ? categoryName : module.CategoryId,
                PreflightStatus = statusById.TryGetValue(module.Id, out string? status) ? status : ModulesViewModel.UnknownStatus,
                RequiresInteractiveOptions = module.Operations.Any(
                    static operation => operation.Data.ContainsKey("interactive")),
                Operations = [.. module.Operations.Select(static operation => new ModuleOperationRow
                {
                    OperationId = operation.OperationId,
                    Type = operation.Type,
                    Target = CatalogDisplay.DescribeOperation(operation.Type, operation.Data),
                })],
            });
        }

        return rows;
    }

    /// <summary>
    /// 用引擎实时状态覆盖预检快照（实时状态优先，因为它反映的是此刻的系统）。
    /// 返回被更新的行数；调用方据此决定要不要重新过滤。
    /// </summary>
    public static int ApplyLiveStatus(
        List<ModuleRow> rows,
        IReadOnlyDictionary<string, Services.ModuleLiveState> liveStates)
    {
        if (liveStates.Count == 0)
        {
            return 0;
        }

        int updated = 0;
        for (int index = 0; index < rows.Count; index++)
        {
            ModuleRow row = rows[index];
            if (!liveStates.TryGetValue(row.Id, out Services.ModuleLiveState? live) ||
                string.IsNullOrEmpty(live.Status))
            {
                continue;
            }

            rows[index] = row with { PreflightStatus = live.Status, HasPendingApply = live.HasPending };
            updated++;
        }

        return updated;
    }
}

/// <summary>
/// Modules page: category / search / risk / status filtering over the read-only catalog.
/// </summary>
public sealed class ModulesViewModel : ViewModelBase
{
    public const string AllCategoriesId = "";
    public const string AllFilter = "全部";
    public const string UnknownStatus = "Unknown";

    private readonly List<ModuleRow> _allRows = [];
    private string _searchText = string.Empty;
    private CategoryFilterItem? _selectedCategory;
    private string _selectedRiskFilter = AllFilter;
    private string _selectedStatusFilter = AllFilter;
    private ModuleRow? _selectedModule;
    private string _resultSummary = string.Empty;

    public ModulesViewModel()
    {
        RiskFilters = [AllFilter, "低", "中", "高"];

        // 既包含引擎实时状态，也包含预检快照状态：实时查询不可用时界面回落到预检标签，
        // 筛选器必须能覆盖两种来源，否则用户会看到无法筛选的状态。
        StatusFilters =
        [
            AllFilter,
            "已应用", "未应用", "部分应用", "已锁定", "未知",
            "可用", "可用（有警告）", "当前系统不支持", "配置阻塞",
        ];

        CloseDetailCommand = new RelayCommand(() => SelectedModule = null);
    }

    public System.Collections.ObjectModel.ObservableCollection<CategoryFilterItem> Categories { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<ModuleRow> Modules { get; } = [];

    public IReadOnlyList<string> RiskFilters { get; }

    public IReadOnlyList<string> StatusFilters { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyFilter();
            }
        }
    }

    public CategoryFilterItem? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value))
            {
                ApplyFilter();
            }
        }
    }

    public string SelectedRiskFilter
    {
        get => _selectedRiskFilter;
        set
        {
            if (SetProperty(ref _selectedRiskFilter, value))
            {
                ApplyFilter();
            }
        }
    }

    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
            {
                ApplyFilter();
            }
        }
    }

    /// <summary>
    /// 当前打开详情的模块。为 null 时模块页显示卡片网格；非 null 时显示该模块的详情。
    /// 详情由用户点卡片打开、点「返回模块列表」关闭，不再由过滤自动选中。
    /// </summary>
    public ModuleRow? SelectedModule
    {
        get => _selectedModule;
        set
        {
            if (SetProperty(ref _selectedModule, value))
            {
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    /// <summary>True when a module detail is open (i.e. the page is not showing the card grid).</summary>
    public bool HasSelection => _selectedModule is not null;

    /// <summary>True when the current filter matched nothing（网格的空状态）。</summary>
    public bool HasNoModules => Modules.Count == 0;

    /// <summary>返回卡片网格：关掉详情，但不改变任何过滤条件。</summary>
    public ICommand CloseDetailCommand { get; }

    public string ResultSummary
    {
        get => _resultSummary;
        private set => SetProperty(ref _resultSummary, value);
    }

    /// <summary>
    /// 优化页只收 <see cref="ModuleNature.Optimize"/> 的模块；自定义类（customize / capability / tool）
    /// 归「系统自定义」页。这个分界由目录里的 <c>nature</c> 字段决定，不在这里硬编码模块清单。
    /// </summary>
    public void Initialize(CatalogLoadResult catalog, PreflightReport? preflight)
    {
        _allRows.Clear();
        _allRows.AddRange(ModuleRowFactory.CreateRows(catalog, preflight)
            .Where(static row => row.Module.Nature == ModuleNature.Optimize));

        ModuleCatalogDocument? document = catalog.Modules;

        Categories.Clear();
        Categories.Add(new CategoryFilterItem { Id = AllCategoriesId, Name = "全部模块", Count = _allRows.Count });
        if (document is not null)
        {
            foreach (CatalogCategory category in document.Categories)
            {
                int count = _allRows.Count(row => string.Equals(row.CategoryId, category.Id, StringComparison.OrdinalIgnoreCase));
                // 一个分类如果在这个页面上一个模块都没有（例如「维护与修复」整类都归了自定义页），
                // 就不列出这一项 —— 列一个「维护与修复（0）」只会让人以为模块丢了。
                if (count == 0)
                {
                    continue;
                }

                Categories.Add(new CategoryFilterItem
                {
                    Id = category.Id,
                    Name = category.Name,
                    Count = count,
                });
            }
        }

        _selectedCategory = Categories.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedCategory));

        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        _selectedRiskFilter = AllFilter;
        OnPropertyChanged(nameof(SelectedRiskFilter));
        _selectedStatusFilter = AllFilter;
        OnPropertyChanged(nameof(SelectedStatusFilter));

        ApplyFilter();
    }

    /// <summary>
    /// Overrides the static preflight status with live engine state. Live state is authoritative
    /// because it reflects the system right now; the preflight report may be older or absent.
    /// </summary>
    public void ApplyLiveStatus(IReadOnlyDictionary<string, Services.ModuleLiveState> liveStates)
    {
        if (ModuleRowFactory.ApplyLiveStatus(_allRows, liveStates) == 0)
        {
            return;
        }

        LiveStatusApplied = true;
        ApplyFilter();
    }

    /// <summary>True when live engine state has replaced the preflight snapshot.</summary>
    public bool LiveStatusApplied { get; private set; }

    /// <summary>Pure filter pass, kept internal so tests can drive it without a window.</summary>
    internal void ApplyFilter()
    {
        IEnumerable<ModuleRow> query = _allRows;

        string categoryId = _selectedCategory?.Id ?? AllCategoriesId;
        if (!string.IsNullOrEmpty(categoryId))
        {
            query = query.Where(row => string.Equals(row.CategoryId, categoryId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            string term = _searchText.Trim();
            query = query.Where(row =>
                row.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Description.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(_selectedRiskFilter, AllFilter, StringComparison.Ordinal))
        {
            query = query.Where(row => string.Equals(row.RiskText, _selectedRiskFilter, StringComparison.Ordinal));
        }

        if (!string.Equals(_selectedStatusFilter, AllFilter, StringComparison.Ordinal))
        {
            query = query.Where(row => string.Equals(row.StatusText, _selectedStatusFilter, StringComparison.Ordinal));
        }

        // 先记下打开的是哪个模块：Clear() 会让列表控件把 SelectedItem 置空并回写到 SelectedModule，
        // 所以必须在清空之前取走 id，之后再按 id 找回来。
        string? openModuleId = _selectedModule?.Id;

        Modules.Clear();
        foreach (ModuleRow row in query)
        {
            Modules.Add(row);
        }

        // 过滤不再自动选中任何模块（详情是点卡片打开的，null 就显示网格），
        // 但已经打开的详情要保住，而且必须换到刷新后的那个行实例上：
        // 实时状态刷新会走 ApplyFilter，用 `row with {...}` 替换整行，旧实例的状态是过期的。
        // 模块被过滤掉时（找不到 id）才关掉详情。
        ModuleRow? reopened = openModuleId is null
            ? null
            : Modules.FirstOrDefault(row => string.Equals(row.Id, openModuleId, StringComparison.OrdinalIgnoreCase));

        // 这里刻意用引用比较而不是 SetProperty：SetProperty 按值相等短路，
        // 而 `row with {...}` 之后行实例变了、值却可能仍然相等，那样详情会一直显示刷新前的旧状态。
        if (!ReferenceEquals(reopened, _selectedModule))
        {
            _selectedModule = reopened;
            OnPropertyChanged(nameof(SelectedModule));
            OnPropertyChanged(nameof(HasSelection));
        }

        ResultSummary = $"显示 {Modules.Count} / {_allRows.Count} 个模块";
        OnPropertyChanged(nameof(HasNoModules));
    }
}
