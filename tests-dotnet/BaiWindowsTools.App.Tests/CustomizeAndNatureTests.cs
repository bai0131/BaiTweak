using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.ViewModels;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// 目录的「种类」与「设置页分组」不变量。
/// 这两条守的是**界面会静默少东西**的情形：漏写 nature 的模块会落到优化页，
/// 漏归组的模块根本不会出现在任何页面上，而两者都不会让程序报错。
/// </summary>
public sealed class CatalogNatureTests
{
    private static string ModulesJsonPath => ContentRootLocator.Resolve().ModulesPath;

    [Fact]
    public void EveryModuleStatesItsNatureExplicitly()
    {
        // 契约的默认值是 Optimize，所以漏写不会报错、只会静默跑到优化页 —— 必须直接查原文。
        string json = File.ReadAllText(ModulesJsonPath);
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement modules = document.RootElement.GetProperty("modules");

        List<string> missing = [];
        foreach (System.Text.Json.JsonElement module in modules.EnumerateArray())
        {
            if (!module.TryGetProperty("nature", out System.Text.Json.JsonElement nature) ||
                nature.ValueKind != System.Text.Json.JsonValueKind.String ||
                string.IsNullOrWhiteSpace(nature.GetString()))
            {
                missing.Add(module.GetProperty("id").GetString() ?? "?");
            }
        }

        Assert.True(missing.Count == 0, "以下模块没有写 nature：" + string.Join("、", missing));
    }

    [Fact]
    public void SettingsGroupsCoverEveryNonOptimizeModuleExactlyOnce()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = temp.CreateService().LoadCatalogAsync().GetAwaiter().GetResult();
        ModuleCatalogDocument document = catalog.Modules!;

        List<string> nonOptimize = [.. document.Modules
            .Where(static module => module.Nature != ModuleNature.Optimize)
            .Select(static module => module.Id)];

        List<string> grouped = [.. document.SettingsGroups.SelectMany(static group => group.Modules)];

        Assert.Equal(grouped.Count, grouped.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(
            nonOptimize.Order(StringComparer.OrdinalIgnoreCase),
            grouped.Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(document.SettingsGroups, static group => Assert.False(string.IsNullOrWhiteSpace(group.Name)));
    }

    [Fact]
    public void SettingsGroupsOnlyReferenceExistingModules()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = temp.CreateService().LoadCatalogAsync().GetAwaiter().GetResult();
        ModuleCatalogDocument document = catalog.Modules!;
        HashSet<string> ids = [.. document.Modules.Select(static module => module.Id)];

        foreach (CatalogSettingsGroup group in document.SettingsGroups)
        {
            foreach (string moduleId in group.Modules)
            {
                Assert.True(ids.Contains(moduleId), $"分组 {group.Id} 引用了不存在的模块 {moduleId}");
            }
        }
    }

    [Fact]
    public void AllFourNaturesAreActuallyUsed()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = temp.CreateService().LoadCatalogAsync().GetAwaiter().GetResult();

        HashSet<ModuleNature> used = [.. catalog.Modules!.Modules.Select(static module => module.Nature)];

        // 四类都真的用上了，说明分类不是纸上谈兵（例如 Tool 全被误标成 Customize 就会在这里暴露）。
        Assert.Equal(4, used.Count);
    }
}

/// <summary>优化页：只收 optimize 类，分类计数跟着变。</summary>
public sealed class ModulesPageSplitTests
{
    private static async Task<(ModulesViewModel ViewModel, CatalogLoadResult Catalog)> CreateAsync()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();
        ModulesViewModel viewModel = new();
        viewModel.Initialize(catalog, preflight: null);
        return (viewModel, catalog);
    }

    [Fact]
    public async Task OptimizationPage_HoldsOnlyOptimizeModules()
    {
        (ModulesViewModel viewModel, CatalogLoadResult catalog) = await CreateAsync();

        int expected = catalog.Modules!.Modules.Count(static module => module.Nature == ModuleNature.Optimize);
        Assert.Equal(expected, viewModel.Modules.Count);
        Assert.All(viewModel.Modules, static row => Assert.Equal(ModuleNature.Optimize, row.Module.Nature));
    }

    [Fact]
    public async Task OptimizationPage_HidesCategoriesThatEndUpEmpty()
    {
        (ModulesViewModel viewModel, CatalogLoadResult catalog) = await CreateAsync();

        // 「维护与修复」整类都是工具，在优化页上一个模块都没有 —— 不该列出一个「（0）」的分类。
        Assert.DoesNotContain(viewModel.Categories, static item => item.Id == "MNT");
        Assert.All(viewModel.Categories.Skip(1), static item => Assert.True(item.Count > 0));
        Assert.Equal(viewModel.Modules.Count, viewModel.Categories[0].Count);
        Assert.Equal(
            catalog.Modules!.Categories.Count(category =>
                catalog.Modules.Modules.Any(module =>
                    module.Nature == ModuleNature.Optimize &&
                    string.Equals(module.CategoryId, category.Id, StringComparison.OrdinalIgnoreCase))) + 1,
            viewModel.Categories.Count);
    }
}

/// <summary>自定义页：分组、控件形态、以及开关背后的执行决策。</summary>
public sealed class CustomizeViewModelTests
{
    private static async Task<(CustomizeViewModel ViewModel, CatalogLoadResult Catalog, List<ModuleRow> Applied, List<ModuleRow> RolledBack)> CreateAsync(
        bool applyOk = true,
        bool rollbackOk = true)
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        // 目录里的 locked 模块已被用户删除（NET-02 / MNT-03），注入一个合成样本，
        // 让「锁定行不可执行」这条断言仍有真实目录结构做依托。
        temp.AddSyntheticLockedModule();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();

        List<ModuleRow> applied = [];
        List<ModuleRow> rolledBack = [];
        CustomizeViewModel viewModel = new(
            row =>
            {
                applied.Add(row);
                return Task.FromResult(new SettingsRowOutcome(applyOk, applyOk ? "应用完成。" : "应用失败：测试。"));
            },
            row =>
            {
                rolledBack.Add(row);
                return Task.FromResult(new SettingsRowOutcome(rollbackOk, rollbackOk ? "回滚完成。" : "回滚失败：测试。"));
            });
        viewModel.Initialize(catalog, preflight: null);
        return (viewModel, catalog, applied, rolledBack);
    }

    [Fact]
    public async Task LoadsEveryNonOptimizeModuleIntoSettingsGroups()
    {
        (CustomizeViewModel viewModel, CatalogLoadResult catalog, _, _) = await CreateAsync();

        int expected = catalog.Modules!.Modules.Count(static module => module.Nature != ModuleNature.Optimize);
        int rows = viewModel.Groups.Sum(static group => group.Rows.Count);

        Assert.Equal(expected, rows);
        Assert.Equal(catalog.Modules.SettingsGroups.Count(static group => group.Modules.Count > 0), viewModel.Groups.Count);
        Assert.DoesNotContain("没有归组", viewModel.Summary);
    }

    [Fact]
    public async Task SettingsRowsUseASwitchWhileToolRowsUseAButton()
    {
        (CustomizeViewModel viewModel, _, _, _) = await CreateAsync();

        foreach (SettingsGroupSection group in viewModel.Groups)
        {
            foreach (SettingsRow row in group.Rows)
            {
                bool settingsLike = row.Module.Module.Nature is ModuleNature.Customize or ModuleNature.Capability
                    && !row.Module.Module.ReadOnly;
                Assert.Equal(settingsLike, row.IsSwitch);
            }
        }

        // 工具类必须真的有按钮行，否则「按钮形态」这条路没被走到。
        Assert.Contains(viewModel.Groups.SelectMany(static group => group.Rows), static row => !row.IsSwitch);
    }

    [Fact]
    public async Task NotAppliedRow_Applies_AndAppliedRowRollsBack()
    {
        (CustomizeViewModel viewModel, _, List<ModuleRow> applied, List<ModuleRow> rolledBack) = await CreateAsync();
        SettingsRow row = viewModel.Groups[0].Rows[0];

        await viewModel.RunRowAsync(row);
        Assert.Single(applied);
        Assert.Empty(rolledBack);

        // 状态刷新成「已应用」后，再点应该是回滚。
        row.UpdateModule(row.Module with { PreflightStatus = "Applied" });
        await viewModel.RunRowAsync(row);

        Assert.Single(applied);
        Assert.Single(rolledBack);
    }

    [Fact]
    public async Task ReadOnlyToolRow_NeverRollsBack()
    {
        (CustomizeViewModel viewModel, _, List<ModuleRow> applied, List<ModuleRow> rolledBack) = await CreateAsync();
        SettingsRow row = viewModel.Groups
            .SelectMany(static group => group.Rows)
            .First(static candidate => candidate.Module.Module.ReadOnly);

        // 只读检查（SFC / 启动项查看）本来就没改过东西，状态就算是「已应用」也只该重跑。
        row.UpdateModule(row.Module with { PreflightStatus = "Applied" });
        await viewModel.RunRowAsync(row);

        Assert.Single(applied);
        Assert.Empty(rolledBack);
        Assert.Equal("运行", row.ActionText);
    }

    [Fact]
    public async Task LockedRow_IsNotRunnable()
    {
        (CustomizeViewModel viewModel, _, List<ModuleRow> applied, _) = await CreateAsync();
        SettingsRow row = viewModel.Groups
            .SelectMany(static group => group.Rows)
            .First(static candidate => candidate.IsLocked);

        Assert.False(row.CanRun);
        await viewModel.RunRowAsync(row);
        Assert.Empty(applied);
        Assert.Contains("拒绝运行", row.Note);
    }

    [Fact]
    public async Task FailureIsReportedInsteadOfPretendingItWorked()
    {
        (CustomizeViewModel viewModel, _, _, _) = await CreateAsync(applyOk: false);
        SettingsRow row = viewModel.Groups[0].Rows[0];

        await viewModel.RunRowAsync(row);

        Assert.True(viewModel.StatusFailed);
        Assert.Contains("失败", viewModel.StatusText);
        // 开关不会自己翻过去：状态仍由真实状态推导。
        Assert.False(row.IsOn);
    }

    [Fact]
    public async Task LiveStatusRefresh_MovesTheRowToTheNewInstanceAndUpdatesTheSwitch()
    {
        (CustomizeViewModel viewModel, _, _, _) = await CreateAsync();
        SettingsRow row = viewModel.Groups[0].Rows[0];
        Assert.False(row.IsOn);

        viewModel.ApplyLiveStatus(new Dictionary<string, Services.ModuleLiveState>(StringComparer.OrdinalIgnoreCase)
        {
            [row.Id] = new("Applied", false, false, false, true, true, string.Empty),
        });

        Assert.True(row.IsOn);
        Assert.Equal("回滚", row.ActionText);
    }

    [Fact]
    public async Task OnlyTheLastRowInAGroupHidesItsSeparator()
    {
        (CustomizeViewModel viewModel, _, _, _) = await CreateAsync();

        foreach (SettingsGroupSection group in viewModel.Groups)
        {
            Assert.True(group.Rows[^1].IsLastInGroup);
            Assert.False(group.Rows[^1].ShowSeparator);
            Assert.All(group.Rows.Take(group.Rows.Count - 1), static row => Assert.True(row.ShowSeparator));
        }
    }

    [Fact]
    public async Task BusyPage_SaysSoInsteadOfSilentlyIgnoringTheClick()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();
        TaskCompletionSource<SettingsRowOutcome> gate = new();
        int calls = 0;
        CustomizeViewModel viewModel = new(
            _ =>
            {
                calls++;
                return gate.Task;
            },
            _ => Task.FromResult(new SettingsRowOutcome(true, "回滚完成。")));
        viewModel.Initialize(catalog, preflight: null);

        SettingsRow first = viewModel.Groups[0].Rows[0];
        SettingsRow second = viewModel.Groups[0].Rows[1];

        Task running = viewModel.RunRowAsync(first);
        await viewModel.RunRowAsync(second);

        Assert.Equal(1, calls);
        Assert.Contains("还没结束", viewModel.StatusText);

        gate.SetResult(new SettingsRowOutcome(true, "应用完成。"));
        await running;
        Assert.False(viewModel.IsBusy);
    }
}
