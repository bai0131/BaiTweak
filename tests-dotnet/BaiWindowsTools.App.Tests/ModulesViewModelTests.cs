using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.App.ViewModels;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Tests;

public sealed class ModulesViewModelTests
{
    private static async Task<(ModulesViewModel ViewModel, CatalogLoadResult Catalog)> CreateAsync()
    {
        // 目录数据加载后即驻留内存，临时根可以立刻释放，避免测试残留目录。
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();
        ModulesViewModel viewModel = new();
        viewModel.Initialize(catalog, preflight: null);
        return (viewModel, catalog);
    }

    [Fact]
    public async Task Initialize_LoadsAllModulesAndCategories()
    {
        (ModulesViewModel viewModel, CatalogLoadResult catalog) = await CreateAsync();

        // 期望值取实际加载到的 optimize 类模块数，而不是写死数字：目录增删模块时这条测试不该失败，
        // 它要守的是「优化页展示了全部 optimize 类模块」这个不变量（非 optimize 类归自定义页）。
        int moduleCount = catalog.Modules!.Modules.Count(static module => module.Nature == ModuleNature.Optimize);
        Assert.Equal(moduleCount, viewModel.Modules.Count);
        // "全部模块" 这一项 + 至少有一个 optimize 模块的分类（空分类不列，见另一条测试）。
        Assert.Equal(moduleCount, viewModel.Categories[0].Count);
        Assert.Contains($"显示 {moduleCount} / {moduleCount} 个模块", viewModel.ResultSummary);
        // 初始必须停在卡片网格态：详情由用户点卡片打开，初始化时自动选中会把网格直接顶掉。
        Assert.Null(viewModel.SelectedModule);
        Assert.False(viewModel.HasSelection);
        Assert.False(viewModel.HasNoModules);
    }

    [Fact]
    public async Task DetailState_IsOpenedBySelectingACard_AndClosedByTheBackCommand()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        ModuleRow target = viewModel.Modules[3];
        viewModel.SelectedModule = target;

        Assert.True(viewModel.HasSelection);

        viewModel.CloseDetailCommand.Execute(null);

        // 返回只关详情，不改变过滤条件。
        Assert.Null(viewModel.SelectedModule);
        Assert.False(viewModel.HasSelection);
        Assert.NotEmpty(viewModel.Modules);
    }

    [Fact]
    public async Task ChangingTheFilter_DoesNotOpenADetailByItself()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        viewModel.SearchText = "REG-01";

        Assert.Single(viewModel.Modules);
        Assert.Null(viewModel.SelectedModule);
        Assert.False(viewModel.HasSelection);
    }

    [Fact]
    public async Task ChangingTheFilter_KeepsAnOpenDetail_WhenTheModuleStillMatches()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        ModuleRow target = viewModel.Modules.Single(static row => row.Id == "REG-01");
        viewModel.SelectedModule = target;

        viewModel.SearchText = "REG-01";

        Assert.Equal("REG-01", viewModel.SelectedModule?.Id);
        Assert.True(viewModel.HasSelection);
    }

    [Fact]
    public async Task ChangingTheFilter_ClosesTheDetail_WhenTheModuleNoLongerMatches()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        viewModel.SelectedModule = viewModel.Modules.Single(static row => row.Id == "REG-01");

        viewModel.SearchText = "NET-01";

        Assert.Null(viewModel.SelectedModule);
        Assert.False(viewModel.HasSelection);
    }

    [Fact]
    public async Task LiveStatusRefresh_KeepsTheOpenDetail_AndMovesItToTheRefreshedRow()
    {
        // 实时状态刷新会走 ApplyFilter，而它用 `row with {...}` 换掉整行实例。
        // 若不把详情重新指向新实例，详情里的「预检状态」会一直显示刷新前的旧值。
        (ModulesViewModel viewModel, _) = await CreateAsync();

        ModuleRow before = viewModel.Modules.Single(static row => row.Id == "REG-01");
        viewModel.SelectedModule = before;

        viewModel.ApplyLiveStatus(new Dictionary<string, ModuleLiveState>(StringComparer.OrdinalIgnoreCase)
        {
            ["REG-01"] = new("Applied", false, false, false, true, true, string.Empty),
        });

        ModuleRow? after = viewModel.SelectedModule;
        Assert.NotNull(after);
        Assert.Equal("REG-01", after!.Id);
        Assert.Same(viewModel.Modules.Single(static row => row.Id == "REG-01"), after);
        Assert.Equal("已应用", after.StatusText);
    }

    [Fact]
    public async Task CategoryFilter_NarrowsToSingleCategory()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        CategoryFilterItem registry = viewModel.Categories.Single(static item => item.Id == "REG");
        viewModel.SelectedCategory = registry;

        // 期望值取分类过滤项自己报的数量（它按目录算出来）：加模块时这条测试不该失败，
        // 它要守的是「按分类筛选后列表里只剩该分类的模块」这个不变量。
        Assert.Equal(registry.Count, viewModel.Modules.Count);
        Assert.All(viewModel.Modules, row => Assert.Equal("REG", row.CategoryId));
    }

    [Fact]
    public async Task SearchFilter_MatchesIdNameAndDescription()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        viewModel.SearchText = "REG-01";
        Assert.Single(viewModel.Modules);
        Assert.Equal("REG-01", viewModel.Modules[0].Id);

        viewModel.SearchText = "Copilot";
        Assert.Contains(viewModel.Modules, static row => row.Id == "AI-01");
        Assert.True(viewModel.Modules.Count >= 1);

        // Case-insensitive on IDs.
        viewModel.SearchText = "svc-01";
        Assert.Single(viewModel.Modules);
        Assert.Equal("SVC-01", viewModel.Modules[0].Id);
    }

    [Fact]
    public async Task RiskFilter_KeepsOnlyMatchingRisk()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        viewModel.SelectedRiskFilter = "高";
        Assert.NotEmpty(viewModel.Modules);
        Assert.All(viewModel.Modules, static row => Assert.Equal("高", row.RiskText));

        viewModel.SelectedRiskFilter = "低";
        Assert.All(viewModel.Modules, static row => Assert.Equal("低", row.RiskText));
    }

    [Fact]
    public async Task Filters_CombineAndReset()
    {
        (ModulesViewModel viewModel, CatalogLoadResult catalog) = await CreateAsync();

        viewModel.SelectedCategory = viewModel.Categories.Single(static item => item.Id == "PWR");
        viewModel.SelectedRiskFilter = "中";
        Assert.All(viewModel.Modules, static row =>
        {
            Assert.Equal("PWR", row.CategoryId);
            Assert.Equal("中", row.RiskText);
        });

        viewModel.SelectedCategory = viewModel.Categories[0];
        viewModel.SelectedRiskFilter = ModulesViewModel.AllFilter;
        viewModel.SearchText = string.Empty;
        // 回到「全部模块」时应恢复成加载到的 optimize 模块数，不写死数字。
        Assert.Equal(
            catalog.Modules!.Modules.Count(static module => module.Nature == ModuleNature.Optimize),
            viewModel.Modules.Count);
    }

    [Fact]
    public async Task StatusFilter_UsesPreflightStatus()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();
        // 锁定的模块在目录里全是工具类、归自定义页，所以这里用「不支持」这一档来验预检快照的映射。
        PreflightReport report = new()
        {
            Summary = new PreflightSummary { Total = 51, Ready = 49, Unsupported = 2 },
            Modules =
            [
                new PreflightModule { Id = "SVC-08", Name = "打印服务", Category = "SVC", Risk = "high", Status = "Unsupported" },
                new PreflightModule { Id = "REG-01", Name = "遥测关闭", Category = "REG", Risk = "low", Status = "Ready" },
            ],
        };

        ModulesViewModel viewModel = new();
        viewModel.Initialize(catalog, report);

        viewModel.SelectedStatusFilter = "当前系统不支持";
        Assert.Single(viewModel.Modules);
        Assert.Equal("SVC-08", viewModel.Modules[0].Id);

        viewModel.SelectedStatusFilter = "可用";
        Assert.Single(viewModel.Modules);
        Assert.Equal("REG-01", viewModel.Modules[0].Id);
    }

    [Fact]
    public async Task ExecutionAvailability_BlocksOnlyLockedModules()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        // 目录里锁定的与只读的模块全是工具类、归自定义页，所以优化页上不该有它们
        // （自定义页那边另有 LockedRow_IsNotRunnable / ReadOnlyToolRow_NeverRollsBack 两条测试）。
        Assert.DoesNotContain(viewModel.Modules, static row => row.IsLocked);
        Assert.DoesNotContain(viewModel.Modules, static row => row.IsReadOnly);
        Assert.All(viewModel.Modules, static row =>
        {
            Assert.True(row.CanExecute);
            Assert.False(row.IsLocked);
            // 普通模块说「会请求管理员权限」，交互式模块说「先让你选择具体对象」—— 两种都是可执行的。
            Assert.False(string.IsNullOrWhiteSpace(row.ExecuteBlockedReason));
        });

        // 交互式模块（DNS / AppX）可以执行：点击后会先弹出选择对话框确定具体对象。
        ModuleRow interactive = viewModel.Modules.Single(static row => row.Id == "NET-01");
        Assert.True(interactive.RequiresInteractiveOptions);
        Assert.True(interactive.CanExecute);
        Assert.True(interactive.CanExecuteInteractive);
        Assert.Contains("选择", interactive.ExecuteBlockedReason);
    }

    [Fact]
    public async Task EveryModule_ExposesItsUnderlyingOperations()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        Assert.All(viewModel.Modules, static row =>
        {
            Assert.NotEmpty(row.Operations);
            Assert.All(row.Operations, static operation =>
            {
                Assert.False(string.IsNullOrWhiteSpace(operation.OperationId));
                Assert.False(string.IsNullOrWhiteSpace(operation.Type));
            });
        });

        ModuleRow network = viewModel.Modules.Single(static row => row.Id == "NET-01");
        Assert.Equal("dns", network.Operations[0].Type);
    }

    [Fact]
    public async Task HighRiskModules_AreFlaggedForConfirmation()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        ModuleRow search = viewModel.Modules.Single(static row => row.Id == "SVC-02");
        Assert.True(search.NeedConfirm);
        Assert.Equal(ModuleRisk.High, search.Risk);
        Assert.Contains("需二次确认", search.Badges);
    }

    [Fact]
    public async Task ApplyLiveStatus_ReplacesPreflightStatusWithEngineState()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();
        Assert.Equal("未知", viewModel.Modules.Single(static row => row.Id == "REG-01").StatusText);

        Dictionary<string, ModuleLiveState> live = new(StringComparer.OrdinalIgnoreCase)
        {
            ["REG-01"] = new("Applied", false, false, false, true, true, string.Empty),
            ["SVC-02"] = new("Partial", false, false, true, false, true, string.Empty),
            ["REG-04"] = new("NotApplied", false, true, false, false, true, string.Empty),
        };

        viewModel.ApplyLiveStatus(live);

        Assert.True(viewModel.LiveStatusApplied);
        ModuleRow registry = viewModel.Modules.Single(static row => row.Id == "REG-01");
        Assert.Equal("已应用", registry.StatusText);
        Assert.True(registry.HasPendingApply);
        Assert.Contains("有未回滚记录", registry.Badges);

        Assert.Equal("部分应用", viewModel.Modules.Single(static row => row.Id == "SVC-02").StatusText);
        Assert.Equal("未应用", viewModel.Modules.Single(static row => row.Id == "REG-04").StatusText);

        // 未在实时结果中出现的模块保持原状态，不会被误标。
        Assert.Equal("未知", viewModel.Modules.Single(static row => row.Id == "REG-06").StatusText);
    }

    [Fact]
    public async Task Badges_ReportExplorerRestartForExactlyTheModulesTheCatalogMarks()
    {
        (ModulesViewModel viewModel, CatalogLoadResult catalog) = await CreateAsync();

        // 期望值取自目录本身而不是写死模块清单：目录增删这类模块时这条测试不该失败，
        // 它守的是「目录标了 needsExplorerRestart 的模块，界面上就找得到这条提示」这个不变量。
        // 只遍历这一页上的模块（非 optimize 类归自定义页，另有测试）。
        IReadOnlyList<CatalogModule> modules =
            [.. catalog.Modules!.Modules.Where(static module => module.Nature == ModuleNature.Optimize)];
        Assert.Contains(modules, static module => module.NeedsExplorerRestart);

        foreach (CatalogModule module in modules)
        {
            ModuleRow row = viewModel.Modules.Single(item => item.Id == module.Id);
            if (module.NeedsExplorerRestart)
            {
                Assert.Contains("需重启资源管理器", row.Badges);
            }
            else
            {
                Assert.DoesNotContain("需重启资源管理器", row.Badges);
            }
        }
    }

    [Fact]
    public async Task ApplyLiveStatus_IgnoresEmptyPayload()
    {
        (ModulesViewModel viewModel, CatalogLoadResult catalog) = await CreateAsync();

        viewModel.ApplyLiveStatus(new Dictionary<string, ModuleLiveState>());

        Assert.False(viewModel.LiveStatusApplied);
        Assert.Equal(
            catalog.Modules!.Modules.Count(static module => module.Nature == ModuleNature.Optimize),
            viewModel.Modules.Count);
    }

    [Fact]
    public async Task StatusFilter_SupportsLiveEngineStates()
    {
        (ModulesViewModel viewModel, _) = await CreateAsync();

        // 筛选下拉必须提供实时状态选项，否则用户无法筛选界面实际显示的标签。
        foreach (string expected in new[] { "已应用", "未应用", "部分应用", "已锁定", "未知" })
        {
            Assert.Contains(expected, viewModel.StatusFilters);
        }

        viewModel.ApplyLiveStatus(new Dictionary<string, ModuleLiveState>(StringComparer.OrdinalIgnoreCase)
        {
            ["REG-01"] = new("Applied", false, false, false, false, true, string.Empty),
            ["SVC-02"] = new("Partial", true, false, true, false, true, string.Empty),
            ["REG-04"] = new("NotApplied", false, true, false, false, true, string.Empty),
        });

        viewModel.SelectedStatusFilter = "已应用";
        Assert.Single(viewModel.Modules);
        Assert.Equal("REG-01", viewModel.Modules[0].Id);

        viewModel.SelectedStatusFilter = "部分应用";
        Assert.Single(viewModel.Modules);
        Assert.Equal("SVC-02", viewModel.Modules[0].Id);

        viewModel.SelectedStatusFilter = "未应用";
        Assert.Single(viewModel.Modules);
        Assert.Equal("REG-04", viewModel.Modules[0].Id);
    }
}
