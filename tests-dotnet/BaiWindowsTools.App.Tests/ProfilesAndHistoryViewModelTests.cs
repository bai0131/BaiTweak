using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.ViewModels;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Tests;

public sealed class ProfilesViewModelTests
{
    [Fact]
    public async Task Initialize_ResolvesAllProfileModuleNames()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();
        ProfilesViewModel viewModel = new();

        viewModel.Initialize(catalog);

        // 期望值取目录里的实际预设数：加预设时这条测试不该失败，它守的是「每个预设都被解析出来」。
        Assert.Equal(catalog.Profiles!.Profiles.Count, viewModel.Profiles.Count);
        Assert.NotNull(viewModel.SelectedProfile);
        Assert.All(viewModel.Profiles, static profile =>
        {
            Assert.True(profile.ModuleCount > 0, $"{profile.Id} 应当包含模块");
            Assert.False(profile.HasMissingModules, $"{profile.Id} 不应引用不存在的模块");
            Assert.False(string.IsNullOrWhiteSpace(profile.ModuleSummary));
        });
        Assert.Contains("privacy-essential", viewModel.Profiles.Select(static profile => profile.Id));
    }

    [Fact]
    public async Task Initialize_FlagsProfilesThatReferenceMissingModules()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await temp.CreateService().LoadCatalogAsync();
        ProfileCatalogDocument profiles = new()
        {
            SchemaVersion = 2,
            CatalogVersion = "1.0.0",
            Profiles =
            [
                new()
                {
                    Id = "broken",
                    Name = "损坏预设",
                    ModuleIds = ["REG-01", "NO-SUCH-MODULE"],
                },
            ],
        };

        ProfilesViewModel viewModel = new();
        viewModel.Initialize(catalog with { Profiles = profiles });

        ProfileRow row = Assert.Single(viewModel.Profiles);
        Assert.True(row.HasMissingModules);
        Assert.Contains("NO-SUCH-MODULE", row.MissingSummary);
        Assert.Single(row.ModuleNames);
    }
}

public sealed class HistoryViewModelTests
{
    [Fact]
    public void Initialize_ShowsEmptyState_WhenJournalAbsent()
    {
        HistoryViewModel viewModel = new();

        viewModel.Initialize(JournalData.Empty);

        Assert.True(viewModel.IsEmpty);
        Assert.Empty(viewModel.Entries);
        Assert.Contains("尚无变更记录", viewModel.Summary);
        Assert.Contains("事务 ID", viewModel.InteractionNotice);
        Assert.Equal("未选中任何可回滚记录", viewModel.SelectedCountText);
    }

    private static JournalData JournalWithTransactions() => new()
    {
        FormatKind = "v2",
        Entries =
        [
            new JournalEntry
            {
                ModuleId = "SVC-01", Action = "apply", State = "Applied", Timestamp = "2026-09-16T02:00:00Z",
                OperationCount = 4, TransactionId = "68cdc3bb-1111-4000-8000-000000000001",
            },
            new JournalEntry
            {
                ModuleId = "REG-01", Action = "apply", State = "Reverted", Timestamp = "2026-09-16T01:00:00Z",
                OperationCount = 4, Reverted = true, TransactionId = "68cdc3bb-2222-4000-8000-000000000002",
            },
            new JournalEntry
            {
                ModuleId = "REG-01", Action = "rollback", State = "Reverted", Timestamp = "2026-09-16T01:05:00Z",
                OperationCount = 4, TransactionId = "68cdc3bb-3333-4000-8000-000000000003",
            },
        ],
    };

    [Fact]
    public void Initialize_MapsV2TransactionsToRows()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithTransactions());

        Assert.False(viewModel.IsEmpty);
        Assert.Equal(3, viewModel.Entries.Count);
        Assert.Contains("v2 事务日志", viewModel.FormatText);
        Assert.Contains("1 项尚未还原", viewModel.Summary);

        JournalRow first = viewModel.Entries[0];
        Assert.Equal("已应用", first.StateText);
        Assert.Equal("应用", first.ActionText);
        Assert.Equal("4 项操作", first.OperationCountText);
        Assert.True(first.IsActive);
        Assert.Equal("未还原", first.ActiveText);

        Assert.Equal("已还原", viewModel.Entries[1].StateText);
        Assert.False(viewModel.Entries[1].IsActive);
        Assert.Empty(viewModel.Entries[1].ActiveText);
    }

    [Fact]
    public void OnlyUnrevertedAppliesWithATransactionIdAreSelectable()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithTransactions());

        Assert.True(viewModel.Entries[0].CanRollback, "未还原的 Apply 可以回滚");
        Assert.False(viewModel.Entries[1].CanRollback, "已还原的 Apply 不需要回滚");
        Assert.False(viewModel.Entries[2].CanRollback, "回滚记录本身不能回滚");
        Assert.Contains("无需回滚", viewModel.Entries[1].RollbackHint);
    }

    [Fact]
    public void LegacyRecordsWithoutTransactionIdAreNotSelectable()
    {
        // 旧版数组账本没有事务 ID；界面必须明确不可回滚，而不是静默跳过或按模块猜测。
        HistoryViewModel viewModel = new();
        viewModel.Initialize(new JournalData
        {
            FormatKind = "legacy",
            Entries =
            [
                new JournalEntry { ModuleId = "REG-13", Action = "apply", State = "applied", Timestamp = "2026-09-15 18:19:37", OperationCount = 1 },
            ],
        });

        Assert.Contains("旧版数组", viewModel.FormatText);
        JournalRow row = Assert.Single(viewModel.Entries);
        Assert.False(row.CanRollback);
        Assert.Contains("没有事务 ID", row.RollbackHint);
        Assert.Empty(viewModel.SelectedTransactionIds());
    }

    [Fact]
    public void SelectAllActive_AndClearSelection_OnlyTouchRollbackableRows()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithTransactions());

        viewModel.SelectAllActiveCommand.Execute(null);
        IReadOnlyList<string> selected = viewModel.SelectedTransactionIds();
        Assert.Equal("68cdc3bb-1111-4000-8000-000000000001", Assert.Single(selected));
        Assert.Equal("已选中 1 条可回滚记录", viewModel.SelectedCountText);

        viewModel.ClearSelectionCommand.Execute(null);
        Assert.Empty(viewModel.SelectedTransactionIds());
        Assert.False(viewModel.HasSelection);
    }

    [Fact]
    public async Task RollbackSelected_SendsTransactionIdsAndReportsOutcome()
    {
        List<string> received = [];
        HistoryViewModel viewModel = new(ids =>
        {
            received.AddRange(ids);
            return Task.FromResult(new TransactionRollbackOutcome(true, "已回滚 1 条记录。", []));
        });
        viewModel.Initialize(JournalWithTransactions());
        viewModel.SelectAllActiveCommand.Execute(null);

        // AsyncRelayCommand 的 CanExecute 依赖选择状态，这里直接驱动执行路径。
        viewModel.RollbackSelectedCommand.Execute(null);
        for (int attempt = 0; attempt < 50 && !viewModel.LastResultText.Contains("已回滚"); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.Equal("68cdc3bb-1111-4000-8000-000000000001", Assert.Single(received));
        Assert.False(viewModel.LastResultFailed);
        Assert.Contains("已回滚", viewModel.LastResultText);
    }

    [Fact]
    public void RollbackCommand_IsUnavailableWithoutAnExecutor()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithTransactions());
        viewModel.SelectAllActiveCommand.Execute(null);

        Assert.True(viewModel.HasSelection);
        Assert.False(viewModel.RollbackSelectedCommand.CanExecute(null),
            "没有执行服务时不能提供回滚入口，避免给出无法兑现的按钮");
    }
}
