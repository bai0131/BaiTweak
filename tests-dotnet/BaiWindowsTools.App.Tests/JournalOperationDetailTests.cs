using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// 账本逐操作明细：快照渲染、解析与历史页展示。
/// 数据形状取自真实账本（注册表捕获对象、服务捕获对象、任务数组、旧版仅存条数的 ops）。
/// </summary>
public sealed class JournalValueFormatterTests
{
    private static string Format(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return JournalValueFormatter.Format(document.RootElement);
    }

    [Fact]
    public void RendersRegistryCaptureStates()
    {
        Assert.Equal("键不存在", Format("""{"keyExists":false,"exists":false,"kind":null,"data":null}"""));
        Assert.Equal("值不存在", Format("""{"keyExists":true,"exists":false,"kind":null,"data":null}"""));
        Assert.Equal("0（DWord）", Format("""{"keyExists":true,"exists":true,"kind":"DWord","data":0}"""));
        Assert.Equal("hello（String）", Format("""{"keyExists":true,"exists":true,"kind":"String","data":"hello"}"""));
    }

    [Fact]
    public void RendersScalarsAndMissingValues()
    {
        Assert.Equal("（无）", Format("null"));
        Assert.Equal("（空字符串）", Format("\"\""));
        Assert.Equal("0", Format("\"0\""));
        Assert.Equal("5", Format("5"));
        Assert.Equal("true", Format("true"));
    }

    [Fact]
    public void RendersProviderSpecificSnapshots()
    {
        Assert.Equal("Start=2（运行中）", Format("""{"start":2,"running":true}"""));
        Assert.Equal("Start=4（已停止）", Format("""{"start":4,"running":false}"""));
        Assert.Equal("AC=0，DC=1", Format("""{"ac":0,"dc":1,"scheme":"381b4222"}"""));
        Assert.Equal("已禁用", Format("""{"enabled":false}"""));
        Assert.Equal("0", Format("""{"value":"0"}"""));
    }

    [Fact]
    public void RendersArraysWithATotalCount()
    {
        string text = Format("""
        [
          {"path":"\\Microsoft\\X\\","name":"Task1","state":"Ready"},
          {"path":"\\Microsoft\\X\\","name":"Task2","state":"Ready"},
          {"path":"\\Microsoft\\X\\","name":"Task3","state":"Disabled"},
          {"path":"\\Microsoft\\X\\","name":"Task4","state":"Disabled"},
          {"path":"\\Microsoft\\X\\","name":"Task5","state":"Disabled"},
          {"path":"\\Microsoft\\X\\","name":"Task6","state":"Disabled"}
        ]
        """);

        // 只展开前几项，但总数必须如实给出，否则界面会让人以为只改了 4 个任务。
        Assert.StartsWith("6 项：", text);
        Assert.EndsWith("…", text);
        Assert.Contains("Task1=Ready", text);
        Assert.DoesNotContain("Task6", text);
        Assert.Equal("（无条目）", Format("[]"));
    }

    [Fact]
    public void TruncatesVeryLongValues()
    {
        string text = Format("\"" + new string('x', 300) + "\"");

        Assert.Equal(201, text.Length);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void FallsBackToKeyValueListForUnknownShapes()
    {
        Assert.Equal("foo=1，bar=baz", Format("""{"foo":1,"bar":"baz"}"""));
    }
}

public sealed class JournalOperationParsingTests
{
    private const string V2Journal = """
    {
      "schemaVersion": 2,
      "engineVersion": "2.0.0",
      "catalogVersion": "1.0.0",
      "updatedAt": "2026-09-16T02:00:10.0000000Z",
      "transactions": [
        {
          "id": "68cdc3bb-1111-4000-8000-000000000001",
          "moduleId": "REG-01",
          "action": "apply",
          "state": "Applied",
          "startedAt": "2026-09-16T02:00:00.0000000Z",
          "completedAt": "2026-09-16T02:00:05.0000000Z",
          "hasChanges": true,
          "reverted": false,
          "ops": [
            {
              "operationId": "REG-01.op01",
              "provider": "registry",
              "type": "registry",
              "target": "HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\DataCollection\\AllowTelemetry",
              "before": { "keyExists": true, "exists": false, "kind": null, "data": null },
              "after": "0",
              "status": "Applied",
              "error": null,
              "detail": "",
              "skipped": false
            },
            {
              "operationId": "REG-01.op02",
              "provider": "registry",
              "target": "HKCU:\\SOFTWARE\\Microsoft\\Siuf\\Rules\\NumberOfSIUFInPeriod",
              "before": { "keyExists": true, "exists": true, "kind": "DWord", "data": 9 },
              "after": "0",
              "status": "Failed",
              "error": "访问被拒绝",
              "detail": "写入失败",
              "skipped": false
            },
            {
              "operationId": "SVC-01.op01",
              "provider": "service",
              "target": "DiagTrack",
              "before": { "start": 2, "running": true },
              "after": "Disabled",
              "status": "Skipped",
              "detail": "服务不存在，已跳过(optional)",
              "skipped": true
            }
          ]
        }
      ]
    }
    """;

    [Fact]
    public async Task ParsesV2OperationDetails()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WriteJournal(V2Journal);

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        JournalEntry entry = Assert.Single(result.Data.Entries);
        Assert.Equal(3, entry.OperationCount);
        Assert.Equal(3, entry.Operations.Count);
        Assert.Equal(1, entry.FailedOperationCount);
        Assert.True(entry.HasFailedOperations);

        JournalOperation created = entry.Operations[0];
        Assert.Equal("REG-01.op01", created.OperationId);
        Assert.Equal("registry", created.Provider);
        Assert.Equal("applied", created.Status);
        Assert.Equal("值不存在", created.BeforeText);
        Assert.Equal("0", created.AfterText);
        Assert.False(created.IsFailure);
        Assert.Contains("AllowTelemetry", created.Target);

        JournalOperation failed = entry.Operations[1];
        Assert.True(failed.IsFailure);
        Assert.Equal("访问被拒绝", failed.Error);
        Assert.Equal("9（DWord）", failed.BeforeText);

        JournalOperation skipped = entry.Operations[2];
        Assert.True(skipped.IsSkipped);
        Assert.False(skipped.IsFailure);
        Assert.Equal("Start=2（运行中）", skipped.BeforeText);
    }

    [Fact]
    public async Task DerivesLegacyOperationStatusFromOkAndSkipped()
    {
        // 旧版数组账本的操作没有 status 字段；界面必须按引擎迁移时的同一套规则推导，
        // 否则“已应用”和“已跳过”会混成一种。
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WriteJournal("""
        [
          {
            "module": "REG-13",
            "ts": "2026-09-15 18:19:37",
            "action": "apply",
            "ok": true,
            "reverted": false,
            "ops": [
              { "type": "registry", "target": "HKCU:\\X", "ok": true, "before": {"keyExists":true,"exists":false}, "after": "1", "detail": "写入" },
              { "type": "task", "target": "\\Microsoft\\X", "ok": true, "skipped": true, "detail": "无可禁用任务" },
              { "type": "service", "target": "DiagTrack", "ok": false, "detail": "服务不存在" }
            ]
          },
          {
            "module": "REG-10",
            "ts": "2026-09-15 18:20:00",
            "action": "rollback",
            "ok": true,
            "reverted": true,
            "ops": [ { "type": "registry", "target": "HKCU:\\Y", "ok": true, "detail": "恢复原值" } ]
          }
        ]
        """);

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        Assert.Equal("legacy", result.Data.FormatKind);
        JournalEntry apply = result.Data.Entries[0];
        Assert.Equal(3, apply.Operations.Count);
        Assert.Equal("applied", apply.Operations[0].Status);
        Assert.Equal("skipped", apply.Operations[1].Status);
        Assert.True(apply.Operations[1].IsSkipped);
        Assert.Equal("failed", apply.Operations[2].Status);
        Assert.True(apply.Operations[2].IsFailure);
        Assert.Equal("值不存在", apply.Operations[0].BeforeText);

        Assert.Equal("reverted", result.Data.Entries[1].Operations[0].Status);
    }

    [Fact]
    public async Task KeepsNumericOpsCountWithoutInventingDetails()
    {
        // 更早的账本只写了条数：条数要保留，但绝不能凭条数编造出不存在的明细。
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WriteJournal("""
        [
          { "module": "REG-01", "ts": "2026-09-14 10:00:00", "action": "apply", "ok": true, "reverted": false, "ops": 3 }
        ]
        """);

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        JournalEntry entry = Assert.Single(result.Data.Entries);
        Assert.Equal(3, entry.OperationCount);
        Assert.Empty(entry.Operations);
        Assert.False(entry.HasFailedOperations);
    }
}

public sealed class HistoryOperationDetailTests
{
    private static JournalData JournalWithOperations() => new()
    {
        FormatKind = "v2",
        Entries =
        [
            new JournalEntry
            {
                ModuleId = "REG-01", Action = "apply", State = "RecoveryRequired",
                Timestamp = "2026-09-16T02:00:00.0000000Z", OperationCount = 2,
                TransactionId = "68cdc3bb-1111-4000-8000-000000000001",
                Operations =
                [
                    new JournalOperation
                    {
                        OperationId = "REG-01.op01", Provider = "registry",
                        Target = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection\AllowTelemetry",
                        Status = "applied", BeforeText = "值不存在", AfterText = "0",
                        Detail = "原值不存在，已删除新建值",
                    },
                    new JournalOperation
                    {
                        OperationId = "REG-01.op02", Provider = "registry",
                        Target = @"HKCU:\SOFTWARE\Microsoft\Siuf\Rules\NumberOfSIUFInPeriod",
                        Status = "failed", BeforeText = "9（DWord）", AfterText = "0",
                        Detail = "写入失败", Error = "访问被拒绝",
                    },
                ],
            },
            new JournalEntry
            {
                ModuleId = "APP-02", Action = "rollback", State = "Reverted",
                Timestamp = "2026-09-16T01:00:00.0000000Z", OperationCount = 1,
                TransactionId = "68cdc3bb-2222-4000-8000-000000000002",
                Reverted = true,
                Operations =
                [
                    new JournalOperation
                    {
                        OperationId = "APP-02.op01", Provider = "appxBackground",
                        Target = "*AiFabric*, *WindowsIntelligence*",
                        Status = "reverted", BeforeText = "[]", AfterText = "[]",
                        Detail = "恢复 0 个后台权限值，失败 0",
                    },
                ],
            },
        ],
    };

    [Fact]
    public void SelectingARowExposesItsOperationDetail()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithOperations());

        Assert.Empty(viewModel.SelectedOperations);
        Assert.False(viewModel.HasSelectedOperations);
        Assert.Contains("选择一条记录", viewModel.DetailHint);
        JournalRow row = viewModel.Entries[0];
        viewModel.SelectedEntry = row;

        Assert.True(viewModel.HasSelectedOperations);
        Assert.Equal(2, viewModel.SelectedOperations.Count);
        Assert.Contains("REG-01", viewModel.SelectedDetailTitle);
        Assert.Contains("应用", viewModel.SelectedDetailTitle);

        OperationRow created = viewModel.SelectedOperations[0];
        Assert.Equal("已应用", created.StatusText);
        Assert.False(created.IsFailure);
        Assert.Equal("写入：值不存在 → 0", created.ChangeText);
        Assert.True(created.HasChangeText);
        Assert.Equal("原值不存在，已删除新建值", created.DetailText);

        OperationRow failed = viewModel.SelectedOperations[1];
        Assert.Equal("失败", failed.StatusText);
        Assert.True(failed.IsFailure);
        Assert.Equal("错误：访问被拒绝", failed.DetailText);
    }

    [Fact]
    public void RollbackOperationsAreLabelledAsRestores()
    {
        // 回滚方向写账本时 before/after 是反过来的，标成“写入”会误导用户。
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithOperations());
        viewModel.SelectedEntry = viewModel.Entries[1];

        OperationRow operation = Assert.Single(viewModel.SelectedOperations);
        Assert.Equal("已还原", operation.StatusText);
        Assert.Equal("还原：[] → []", operation.ChangeText);
    }

    [Fact]
    public void RowsFlagFailedOperationsAndSummaryNamesThem()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithOperations());

        JournalRow failed = viewModel.Entries[0];
        Assert.True(failed.HasFailedOperations);
        Assert.Equal("1 项失败", failed.FailureText);

        JournalRow clean = viewModel.Entries[1];
        Assert.False(clean.HasFailedOperations);
        Assert.Empty(clean.FailureText);

        Assert.Contains("1 条记录含失败操作", viewModel.Summary);
    }

    [Fact]
    public void RecordsWithoutOperationDetailExplainWhyThePanelIsEmpty()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(new JournalData
        {
            FormatKind = "legacy",
            Entries =
            [
                new JournalEntry
                {
                    ModuleId = "REG-13", Action = "apply", State = "applied",
                    Timestamp = "2026-09-15 18:19:37", OperationCount = 3,
                },
            ],
        });

        JournalRow row = Assert.Single(viewModel.Entries);
        Assert.False(row.HasOperations);
        Assert.Equal("3 项操作", row.OperationCountText);

        viewModel.SelectedEntry = row;
        Assert.False(viewModel.HasSelectedOperations);
        Assert.Contains("没有逐操作明细", viewModel.DetailHint);
    }

    [Fact]
    public void EmptyJournalSaysSoInsteadOfAskingForASelection()
    {
        HistoryViewModel viewModel = new();

        viewModel.Initialize(JournalData.Empty);

        Assert.Contains("尚无变更记录", viewModel.DetailHint);
    }

    [Fact]
    public void InterruptedApplyIsOfferedForRollback()
    {
        // 工作进程被强杀留下的记录：state=Applying、hasChanges 还是 false（引擎只在 Apply 收尾时
        // 才写它），但操作已经落盘。界面必须能勾选回滚，否则工具就变成“改了系统却改不回去”。
        HistoryViewModel viewModel = new();
        viewModel.Initialize(new JournalData
        {
            FormatKind = "v2",
            Entries =
            [
                new JournalEntry
                {
                    ModuleId = "REG-01", Action = "apply", State = "Applying",
                    Timestamp = "2026-09-16T02:00:00.0000000Z", TransactionId = "68cdc3bb-1111-4000-8000-000000000001",
                    HasChanges = false, OperationCount = 1,
                    Operations =
                    [
                        new JournalOperation
                        {
                            OperationId = "REG-01.op01", Provider = "registry", Status = "applied",
                            Target = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection\AllowTelemetry",
                            BeforeText = "值不存在", AfterText = "0",
                        },
                    ],
                },
            ],
        });

        JournalRow row = Assert.Single(viewModel.Entries);
        Assert.True(row.IsInterrupted);
        Assert.True(row.IsActive, "中断的 Apply 属于“尚未还原”");
        Assert.Equal("中断待恢复", row.ActiveText);
        Assert.True(row.CanRollback, "中断事务必须可以勾选回滚");
        Assert.Contains("被中断", row.RollbackHint);

        viewModel.SelectAllActiveCommand.Execute(null);
        Assert.Equal("68cdc3bb-1111-4000-8000-000000000001", Assert.Single(viewModel.SelectedTransactionIds()));
        Assert.Contains("被中断", viewModel.Summary);
    }

    [Fact]
    public void InterruptedApplyWithoutRecordedOperationsIsNotPresentedAsChanged()
    {
        // 工作进程在首次操作落盘前就被杀：系统没被改过，不该谎报“有变更待还原”，也不该挡住重复应用。
        HistoryViewModel viewModel = new();
        viewModel.Initialize(new JournalData
        {
            FormatKind = "v2",
            Entries =
            [
                new JournalEntry
                {
                    ModuleId = "REG-01", Action = "apply", State = "Applying",
                    Timestamp = "2026-09-16T02:00:00.0000000Z", TransactionId = "68cdc3bb-2222-4000-8000-000000000002",
                    HasChanges = false, OperationCount = 0,
                },
            ],
        });

        JournalRow row = Assert.Single(viewModel.Entries);
        Assert.True(row.IsInterrupted);
        Assert.False(row.IsActive, "没有任何落盘操作的中断事务不算未还原");
        Assert.Empty(row.ActiveText);
        Assert.False(row.CanRollback);
        Assert.Contains("无需回滚", row.RollbackHint);
    }

    [Fact]
    public void ReinitializingClearsTheSelectedRow()
    {
        // 刷新会整体替换记录集合，旧选中行已不在列表里，明细面板不能继续指向它。
        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithOperations());
        viewModel.SelectedEntry = viewModel.Entries[0];

        viewModel.Initialize(JournalWithOperations());

        Assert.Null(viewModel.SelectedEntry);
        Assert.False(viewModel.HasSelectedOperations);
    }

    [Fact]
    public void TimestampsAreShownInLocalTime()
    {
        string utc = "2026-09-16T02:00:00.0000000Z";
        string expected = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture)
            .ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        HistoryViewModel viewModel = new();
        viewModel.Initialize(JournalWithOperations());

        Assert.Equal(expected, viewModel.Entries[0].TimestampText);
        Assert.DoesNotContain("T", viewModel.Entries[0].TimestampText);
    }

    [Fact]
    public void UnparseableTimestampsAreShownVerbatim()
    {
        HistoryViewModel viewModel = new();
        viewModel.Initialize(new JournalData
        {
            FormatKind = "legacy",
            Entries =
            [
                new JournalEntry { ModuleId = "REG-13", Action = "apply", Timestamp = "未知时间" },
                new JournalEntry { ModuleId = "REG-13", Action = "apply" },
            ],
        });

        Assert.Equal("未知时间", viewModel.Entries[0].TimestampText);
        Assert.Equal("-", viewModel.Entries[1].TimestampText);
    }
}
