using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.App.ViewModels;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// Tests the apply/rollback coordination logic with a fake host, so nothing is ever executed.
/// The important guarantees are: a declined confirmation never sends a request, and refusal reasons
/// (locked / interactive-only / missing host) are reported instead of silently ignored.
/// </summary>
public sealed class ModuleExecutionCoordinatorTests
{
    private sealed class FakeHostLauncher
    {
        public int LaunchCount { get; private set; }

        public List<string> LastArguments { get; } = [];

        public Func<EngineRequest, IEnumerable<EngineEvent>> Respond { get; set; } = request =>
        [
            new EngineEvent
            {
                RequestId = request.RequestId,
                EventType = EngineEventType.RequestCompleted,
                TimestampUtc = DateTimeOffset.UtcNow,
                Message = "done",
                Result = new EngineRequestResult
                {
                    RequestId = request.RequestId,
                    Action = request.Action,
                    Status = ExecutionStatus.Succeeded,
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    Data = JsonDocument.Parse("""{"ok":true}""").RootElement.Clone()
                }
            }
        ];

        public EngineHostClient CreateClient(ContentRootInfo root)
        {
            return new EngineHostClient(root, async (_, arguments) =>
            {
                LaunchCount++;
                LastArguments.Clear();
                LastArguments.AddRange(arguments);
                await RunFakeHostAsync(arguments, Respond);
                return 0;
            });
        }

        private static async Task RunFakeHostAsync(IReadOnlyList<string> arguments,
            Func<EngineRequest, IEnumerable<EngineEvent>> respond)
        {
            string pipeName = arguments[arguments.ToList().IndexOf("--pipe") + 1];
            // 界面的 EngineHostClient 创建管道服务端；假执行服务必须扮演客户端去连接。
            await using System.IO.Pipes.NamedPipeClientStream client = new(
                ".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            await client.ConnectAsync(timeout.Token);

            using StreamReader reader = new(client, System.Text.Encoding.UTF8, leaveOpen: true);
            await using StreamWriter writer = new(client, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            string line = await reader.ReadLineAsync(timeout.Token) ?? throw new InvalidOperationException("no request");
            EngineRequest request = System.Text.Json.JsonSerializer.Deserialize<EngineRequest>(line, ContractJson.Options)!;
            foreach (EngineEvent engineEvent in respond(request))
            {
                await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(engineEvent, ContractJson.Options));
            }
        }
    }

    /// <summary>
    /// Disposable fixture. The temporary content root must outlive the whole test, otherwise the
    /// stubbed host executable would be deleted before the coordinator checks for it.
    /// </summary>
    private sealed class ExecutionContext : IDisposable
    {
        public required TempContentRoot Root { get; init; }

        public required ModuleExecutionCoordinator Coordinator { get; init; }

        public required ModuleRow Row { get; init; }

        public required FakeHostLauncher Host { get; init; }

        /// <summary>Modules of the loaded catalog, so tests can build a profile batch plan.</summary>
        public required IReadOnlyList<CatalogModule> Modules { get; init; }

        /// <summary>The request the fake host most recently received, when capture is enabled.</summary>
        public EngineRequest? LastRequest { get; private set; }

        /// <summary>
        /// Makes the fake host record the request and answer with a plain success. Kept on the
        /// context (rather than returned as a second tuple element) so tests can keep using
        /// <c>using</c> and the temporary content root is never leaked.
        /// </summary>
        public void CaptureRequestAndSucceed()
        {
            Host.Respond = request =>
            {
                LastRequest = request;
                return
                [
                    new EngineEvent
                    {
                        RequestId = request.RequestId,
                        EventType = EngineEventType.RequestCompleted,
                        TimestampUtc = DateTimeOffset.UtcNow,
                        Message = "done",
                        Result = new EngineRequestResult
                        {
                            RequestId = request.RequestId,
                            Action = request.Action,
                            Status = ExecutionStatus.Succeeded,
                            StartedAtUtc = DateTimeOffset.UtcNow,
                            CompletedAtUtc = DateTimeOffset.UtcNow,
                        }
                    }
                ];
            };
        }

        public void Dispose() => Root.Dispose();
    }

    private static async Task<ExecutionContext> CreateAsync(
        string moduleId,
        Func<ExecutionConfirmationRequest, bool>? confirm = null)
    {
        TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        try
        {
            Directory.CreateDirectory(Path.Combine(root.RootPath, "engine"));
            File.WriteAllText(Path.Combine(root.RootPath, "engine", "BaiWindowsTools.EngineHost.exe"), "stub");
            ContentRootInfo info = ContentRootLocator.Resolve(root.RootPath);

            // 目录里的 locked 模块（NET-02 / MNT-03）已被用户删除，而执行链路里
            // 「锁定模块必须被拒」这条约束仍要覆盖，所以注入一个合成样本。
            root.AddSyntheticLockedModule();
            CatalogLoadResult catalog = await root.CreateService().LoadCatalogAsync();
            // 直接从目录造行，不经过 ModulesViewModel：那一页只放 optimize 类，
            // 而这些测试考的是执行链路，模块显示在哪一页与它们无关。
            ModuleRow row = ModuleRowFactory.CreateRows(catalog, preflight: null).Single(m => m.Id == moduleId);

            FakeHostLauncher launcher = new();
            ModuleExecutionCoordinator coordinator = new(
                info,
                confirm ?? (_ => true),
                launcher.CreateClient(info),
                new EngineApiClient(info));

            return new ExecutionContext
            {
                Root = root,
                Coordinator = coordinator,
                Row = row,
                Host = launcher,
                Modules = catalog.Modules?.Modules ?? [],
            };
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }
    [Fact]
    public async Task Declined_confirmation_never_launches_the_host()
    {
        using ExecutionContext ctx = await CreateAsync("REG-13", _ => false);

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.Equal("已取消", ctx.Coordinator.StatusText);
    }

    [Fact]
    public async Task Locked_module_is_refused_before_confirming()
    {
        bool confirmationAsked = false;
        using ExecutionContext ctx = await CreateAsync(TempContentRoot.SyntheticLockedModuleId, _ =>
        {
            confirmationAsked = true;
            return true;
        });

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.False(confirmationAsked, "锁定模块不应弹出确认对话框");
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.True(ctx.Coordinator.LastResultFailed);
        Assert.Contains("完全可逆", ctx.Coordinator.LastResultText);
    }

    [Fact]
    public async Task Interactive_module_is_refused_with_the_reason()
    {
        using ExecutionContext ctx = await CreateAsync("NET-01");

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.Contains("交互式选项", ctx.Coordinator.LastResultText);
    }

    [Fact]
    public async Task High_risk_module_reports_the_risk_in_the_confirmation()
    {
        ExecutionConfirmationRequest? seen = null;
        using ExecutionContext ctx = await CreateAsync("SVC-02", request =>
        {
            seen = request;
            return false;
        });

        await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.NotNull(seen);
        Assert.Single(seen!.HighRiskModuleLines);
        Assert.Contains("SVC-02", seen.HighRiskModuleLines[0]);
        Assert.True(seen.NeedsRestorePoint, "高风险模块默认需要还原点");
        Assert.Equal(0, ctx.Host.LaunchCount);
    }

    [Fact]
    public async Task Confirmed_apply_sends_module_id_and_restore_point_policy()
    {
        using ExecutionContext ctx = await CreateAsync("REG-13");

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.True(ok, ctx.Coordinator.LastResultText);
        Assert.Equal(1, ctx.Host.LaunchCount);
        Assert.Contains("--pipe", ctx.Host.LastArguments);
        Assert.Contains("--nonce", ctx.Host.LastArguments);
        Assert.Contains("--content-root", ctx.Host.LastArguments);
        Assert.False(ctx.Coordinator.LastResultFailed);
        Assert.True(ctx.Coordinator.HasProgressLog);
    }

    [Fact]
    public async Task High_risk_apply_uses_required_restore_point_and_confirmation()
    {
        EngineRequest? captured = null;
        using ExecutionContext ctx = await CreateAsync("SVC-02");
        ctx.Host.Respond = request =>
        {
            captured = request;
            return
            [
                new EngineEvent
                {
                    RequestId = request.RequestId,
                    EventType = EngineEventType.RequestCompleted,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Message = "done",
                    Result = new EngineRequestResult
                    {
                        RequestId = request.RequestId,
                        Action = request.Action,
                        Status = ExecutionStatus.Succeeded,
                        StartedAtUtc = DateTimeOffset.UtcNow,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                    }
                }
            ];
        };

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.True(ok, ctx.Coordinator.LastResultText);
        Assert.NotNull(captured);
        Assert.Equal(["SVC-02"], captured!.ConfirmedRiskIds);
        Assert.Equal(RestorePointPolicy.Required, captured.RestorePointPolicy);
    }

    [Fact]
    public async Task Skipped_restore_point_is_honoured_when_the_user_opts_out()
    {
        EngineRequest? captured = null;
        using ExecutionContext ctx = await CreateAsync("REG-13", request =>
        {
            request.SkipRestorePoint = true;
            return true;
        });
        ctx.Host.Respond = request =>
        {
            captured = request;
            return
            [
                new EngineEvent
                {
                    RequestId = request.RequestId,
                    EventType = EngineEventType.RequestCompleted,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Message = "done",
                    Result = new EngineRequestResult
                    {
                        RequestId = request.RequestId,
                        Action = request.Action,
                        Status = ExecutionStatus.Succeeded,
                        StartedAtUtc = DateTimeOffset.UtcNow,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                    }
                }
            ];
        };

        await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.NotNull(captured);
        Assert.Equal(RestorePointPolicy.Skip, captured!.RestorePointPolicy);
    }

    [Fact]
    public async Task Host_failure_is_surfaced_as_failed_result()
    {
        using ExecutionContext ctx = await CreateAsync("REG-13");
        ctx.Host.Respond = request =>
        [
            new EngineEvent
            {
                RequestId = request.RequestId,
                EventType = EngineEventType.RequestFailed,
                TimestampUtc = DateTimeOffset.UtcNow,
                Level = EngineLogLevel.Error,
                Message = "InvalidRequest: module is high risk and must be confirmed explicitly.",
                Result = new EngineRequestResult
                {
                    RequestId = request.RequestId,
                    Action = request.Action,
                    Status = ExecutionStatus.Failed,
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    ErrorCode = EngineErrorCode.InvalidRequest
                }
            }
        ];

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.True(ctx.Coordinator.LastResultFailed);
        Assert.Contains("必须被确认", ctx.Coordinator.LastResultText.Replace("must be confirmed explicitly", "必须被确认"));
    }

    [Fact]
    public async Task Rollback_is_refused_for_locked_modules()
    {
        using ExecutionContext ctx = await CreateAsync(TempContentRoot.SyntheticLockedModuleId);

        bool ok = await ctx.Coordinator.RollbackModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.Equal(0, ctx.Host.LaunchCount);
    }

    [Fact]
    public async Task Missing_host_is_reported_instead_of_launching()
    {
        using TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        ContentRootInfo info = ContentRootLocator.Resolve(root.RootPath);
        CatalogLoadResult catalog = await root.CreateService().LoadCatalogAsync();
        ModuleRow row = ModuleRowFactory.CreateRows(catalog, preflight: null).Single(m => m.Id == "REG-13");

        ModuleExecutionCoordinator coordinator = new(info, _ => true);
        Assert.False(coordinator.HostAvailable);

        bool ok = await coordinator.ApplyModuleAsync(row);

        Assert.False(ok);
        Assert.Contains("未找到执行服务", coordinator.LastResultText);
    }

    [Fact]
    public async Task Interactive_module_without_a_resolver_is_refused_before_any_request()
    {
        // 没有选择界面时，交互式模块必须被拒绝，而不是把缺少选项的请求发给执行服务。
        using ExecutionContext ctx = await CreateAsync("NET-01");

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.Contains("交互式选项", ctx.Coordinator.LastResultText);
    }

    [Fact]
    public async Task Interactive_options_are_collected_and_sent_keyed_by_operation_id()
    {
        using ExecutionContext ctx = await CreateAsync("NET-01");
        ctx.CaptureRequestAndSucceed();
        IReadOnlyDictionary<string, JsonElement> provided = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["NET-01.op01"] = JsonDocument.Parse("""{"nicIndex":17,"servers":["1.1.1.1"],"dhcp":false}""").RootElement.Clone()
        };
        ctx.Coordinator.UseInteractiveOptionsResolver(_ =>
            Task.FromResult<IReadOnlyDictionary<string, JsonElement>?>(provided));

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.True(ok, ctx.Coordinator.LastResultText);
        EngineRequest? request = ctx.LastRequest;
        Assert.NotNull(request);
        Assert.True(request!.Options.ContainsKey("NET-01.op01"), "选项必须以 operationId 为键传给执行服务");
        Assert.Equal(17, request.Options["NET-01.op01"].GetProperty("nicIndex").GetInt32());
    }

    [Fact]
    public async Task Cancelled_interactive_selection_sends_nothing()
    {
        using ExecutionContext ctx = await CreateAsync("APP-01");
        ctx.Coordinator.UseInteractiveOptionsResolver(_ =>
            Task.FromResult<IReadOnlyDictionary<string, JsonElement>?>(null));

        bool ok = await ctx.Coordinator.ApplyModuleAsync(ctx.Row);

        Assert.False(ok);
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.Equal("已取消", ctx.Coordinator.StatusText);
    }

    // ---------- 预设一键应用 ----------
    // 预设此前只有展示、没有执行入口。批量规则与文本界面一致：只把「不需要逐项选择、不需要高风险确认」
    // 的模块一次提交；其余必须被跳过**并写明原因**，否则一个 6 个模块的预设只跑了 3 个也会看着像成功。

    [Fact]
    public async Task Profile_plan_applies_batchable_modules_and_names_every_skipped_one()
    {
        using TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        root.AddSyntheticLockedModule();
        CatalogLoadResult catalog = await root.CreateService().LoadCatalogAsync();

        ProfileApplyPlan plan = ModuleExecutionCoordinator.BuildProfilePlan(
            catalog.Modules!.Modules,
            ["REG-01", TempContentRoot.SyntheticLockedModuleId, "NET-01", "SVC-02", "MNT-04", "NO-SUCH", "UI-24"]);

        Assert.Equal(["REG-01", "UI-24"], plan.Modules.Select(static module => module.Id));
        Assert.Equal(5, plan.SkippedLines.Count);
        Assert.Contains(plan.SkippedLines, static line => line.Contains(TempContentRoot.SyntheticLockedModuleId) && line.Contains("不可执行"));
        Assert.Contains(plan.SkippedLines, static line => line.Contains("NET-01") && line.Contains("逐项选择"));
        Assert.Contains(plan.SkippedLines, static line => line.Contains("SVC-02") && line.Contains("高风险"));
        Assert.Contains(plan.SkippedLines, static line => line.Contains("MNT-04") && line.Contains("只读"));
        Assert.Contains(plan.SkippedLines, static line => line.Contains("NO-SUCH") && line.Contains("不存在"));
        Assert.True(plan.IncludesExplorerRestart);
        Assert.False(plan.NeedsExplorerRestartNotice, "预设里已经包含重启资源管理器时不再重复提示");
    }

    [Fact]
    public async Task Shipped_ui_profiles_are_fully_batchable()
    {
        using TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        CatalogLoadResult catalog = await root.CreateService().LoadCatalogAsync();
        IReadOnlyList<CatalogModule> modules = catalog.Modules!.Modules;

        foreach (string profileId in new[] { "ui-explorer", "ui-taskbar" })
        {
            CatalogProfile profile = catalog.Profiles!.Profiles.Single(p => p.Id == profileId);
            ProfileApplyPlan plan = ModuleExecutionCoordinator.BuildProfilePlan(modules, profile.ModuleIds);
            Assert.Empty(plan.SkippedLines);
            Assert.Equal(profile.ModuleIds.Count, plan.Modules.Count);
            Assert.True(plan.IncludesExplorerRestart, $"{profileId} 的最后一步应当是重启资源管理器");
        }

        // 不包含重启模块的预设必须给出「要重启资源管理器」的提示。
        CatalogProfile gaming = catalog.Profiles!.Profiles.Single(p => p.Id == "gaming-gpu");
        ProfileApplyPlan gamingPlan = ModuleExecutionCoordinator.BuildProfilePlan(modules, gaming.ModuleIds);
        Assert.Empty(gamingPlan.SkippedLines);
        Assert.False(gamingPlan.IncludesExplorerRestart);
        Assert.False(gamingPlan.NeedsExplorerRestartNotice, "游戏与显卡类的改动不由 Explorer 读取，不该提示重启它");
    }

    [Fact]
    public async Task Profile_apply_sends_every_planned_module_in_one_request()
    {
        using ExecutionContext ctx = await CreateAsync("REG-13");
        ctx.CaptureRequestAndSucceed();
        CatalogProfile profile = new()
        {
            Id = "test-profile",
            Name = "测试预设",
            ModuleIds = ["REG-13", "UI-01", TempContentRoot.SyntheticLockedModuleId],
        };

        bool ok = await ctx.Coordinator.ApplyProfileAsync(profile, ctx.Modules);

        Assert.True(ok, ctx.Coordinator.LastResultText);
        Assert.Equal(1, ctx.Host.LaunchCount);
        Assert.Equal(["REG-13", "UI-01"], ctx.LastRequest!.ModuleIds);
        Assert.Contains(TempContentRoot.SyntheticLockedModuleId, ctx.Coordinator.LastResultText);
        Assert.Contains("不可执行", ctx.Coordinator.LastResultText);
        Assert.Contains("重启资源管理器", ctx.Coordinator.LastResultText);
    }

    [Fact]
    public async Task Declined_profile_confirmation_never_launches_the_host()
    {
        using ExecutionContext ctx = await CreateAsync("REG-13", _ => false);
        CatalogProfile profile = new() { Id = "test-profile", Name = "测试预设", ModuleIds = ["REG-13"] };

        bool ok = await ctx.Coordinator.ApplyProfileAsync(profile, ctx.Modules);

        Assert.False(ok);
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.Equal("已取消", ctx.Coordinator.StatusText);
    }

    [Fact]
    public async Task Profile_with_nothing_batchable_is_reported_without_confirming()
    {
        bool confirmationAsked = false;
        using ExecutionContext ctx = await CreateAsync("REG-13", _ =>
        {
            confirmationAsked = true;
            return true;
        });
        CatalogProfile profile = new() { Id = "test-profile", Name = "测试预设", ModuleIds = [TempContentRoot.SyntheticLockedModuleId, "NET-01"] };

        bool ok = await ctx.Coordinator.ApplyProfileAsync(profile, ctx.Modules);

        Assert.False(ok);
        Assert.False(confirmationAsked, "没有可执行模块时不该弹确认");
        Assert.Equal(0, ctx.Host.LaunchCount);
        Assert.Contains("没有可批量应用的模块", ctx.Coordinator.LastResultText);
        Assert.Contains(TempContentRoot.SyntheticLockedModuleId, ctx.Coordinator.LastResultText);
    }

    [Fact]
    public async Task Single_module_apply_tells_the_user_to_restart_explorer_when_needed()
    {
        using ExecutionContext ctx = await CreateAsync("UI-01");
        ctx.CaptureRequestAndSucceed();

        Assert.True(await ctx.Coordinator.ApplyModuleAsync(ctx.Row));
        Assert.Contains("重启资源管理器", ctx.Coordinator.LastResultText);
        Assert.Contains("UI-24", ctx.Coordinator.LastResultText);
    }

    [Fact]
    public async Task Single_module_apply_stays_quiet_when_no_explorer_restart_is_needed()
    {
        using ExecutionContext ctx = await CreateAsync("SYS-01");
        ctx.CaptureRequestAndSucceed();

        Assert.True(await ctx.Coordinator.ApplyModuleAsync(ctx.Row));
        Assert.DoesNotContain("重启资源管理器", ctx.Coordinator.LastResultText);
    }
}
