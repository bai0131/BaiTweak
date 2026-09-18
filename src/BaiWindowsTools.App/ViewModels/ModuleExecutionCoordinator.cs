using System.Text.Json;
using System.Windows.Input;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>One line in the execution progress log.</summary>
public sealed class ExecutionLogLine
{
    public required string Text { get; init; }

    public required bool IsError { get; init; }

    public string TimeText { get; init; } = DateTime.Now.ToString("HH:mm:ss");
}

/// <summary>
/// Confirmation request raised by the modules page. The shell turns it into a dialog: the view model
/// must not depend on any WPF window type, and a test can answer it programmatically.
/// </summary>
public sealed class ExecutionConfirmationRequest
{
    public required string Title { get; init; }

    public required string Summary { get; init; }

    public required IReadOnlyList<string> HighRiskModuleLines { get; init; }

    public required bool NeedsRestorePoint { get; init; }

    public bool Confirmed { get; set; }

    public bool SkipRestorePoint { get; set; }
}

/// <summary>
/// Asks the shell to collect interactive choices (DNS adapter/provider, AppX packages) for a module.
/// Returns an operationId-keyed option map, or null when the user cancelled.
/// </summary>
public delegate Task<IReadOnlyDictionary<string, JsonElement>?> InteractiveOptionsResolver(ModuleRow row);

/// <summary>
/// What a profile will actually do. Built before anything runs, so the confirmation dialog can state
/// exactly which modules get applied and which are skipped — and why.
/// </summary>
public sealed record ProfileApplyPlan(
    IReadOnlyList<CatalogModule> Modules,
    IReadOnlyList<string> SkippedLines,
    bool IncludesExplorerRestart,
    bool NeedsExplorerRestartNotice);

/// <summary>
/// Executes module changes through the elevated host. Kept separate from
/// <see cref="ModulesViewModel"/> so filtering/browsing never touches execution state.
/// </summary>
public sealed class ModuleExecutionCoordinator : ViewModelBase
{
    private readonly ContentRootInfo _root;
    private readonly EngineHostClient _hostClient;
    private readonly EngineApiClient _apiClient;
    private readonly Func<ExecutionConfirmationRequest, bool> _confirm;
    private InteractiveOptionsResolver? _optionsResolver;

    private bool _isBusy;
    private string _statusText = string.Empty;
    private string _lastResultText = string.Empty;
    private bool _lastResultFailed;

    public ModuleExecutionCoordinator(
        ContentRootInfo root,
        Func<ExecutionConfirmationRequest, bool> confirm,
        EngineHostClient? hostClient = null,
        EngineApiClient? apiClient = null)
    {
        _root = root;
        _confirm = confirm;
        _hostClient = hostClient ?? new EngineHostClient(root);
        _apiClient = apiClient ?? new EngineApiClient(root);
    }

    /// <summary>
    /// Set by the shell to provide the interactive dialogs. Without it, interactive modules are
    /// refused with a clear reason instead of being sent with missing options.
    /// </summary>
    public void UseInteractiveOptionsResolver(InteractiveOptionsResolver resolver) => _optionsResolver = resolver;

    public System.Collections.ObjectModel.ObservableCollection<ExecutionLogLine> ProgressLog { get; } = [];

    /// <summary>True once at least one progress line exists, so the UI can hide the empty section.</summary>
    public bool HasProgressLog => ProgressLog.Count > 0;

    public ICommand ApplyCommand { get; set; } = null!;

    /// <summary>True while a request is running; the UI disables the action buttons.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string LastResultText
    {
        get => _lastResultText;
        private set => SetProperty(ref _lastResultText, value);
    }

    public bool LastResultFailed
    {
        get => _lastResultFailed;
        private set => SetProperty(ref _lastResultFailed, value);
    }

    public bool HostAvailable => _hostClient.IsAvailable;

    /// <summary>The current user's SID, so the host can refuse to modify a different account.</summary>
    public static string CurrentUserSid =>
        System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;

    /// <summary>
    /// Applies one module after an explicit confirmation. High-risk modules are listed in the
    /// confirmation text and only then added to the confirmed set the host requires.
    /// </summary>
    public async Task<bool> ApplyModuleAsync(ModuleRow row, bool skipRestorePoint = false)
    {
        if (!row.CanExecuteInteractive)
        {
            StatusText = row.ExecuteBlockedReason;
            LastResultFailed = true;
            LastResultText = row.ExecuteBlockedReason;
            return false;
        }

        // 交互式模块必须先拿到选项：缺少选项时执行服务会拒绝，不如在这里就给出清楚的原因。
        IReadOnlyDictionary<string, JsonElement>? options = null;
        if (row.RequiresInteractiveOptions)
        {
            if (_optionsResolver is null)
            {
                LastResultFailed = true;
                LastResultText = "该模块需要交互式选项（DNS 服务器 / 应用勾选），当前未提供选择界面。";
                StatusText = LastResultText;
                return false;
            }

            options = await _optionsResolver(row).ConfigureAwait(true);
            if (options is null || options.Count == 0)
            {
                StatusText = "已取消";
                return false;
            }
        }

        ExecutionConfirmationRequest request = new()
        {
            Title = "确认应用优化",
            Summary = $"将应用模块 {row.Id} {row.Name}。\n\n" + row.Description,
            HighRiskModuleLines = row.NeedConfirm
                ? [$"{row.Id} {row.Name}（高风险，需确认）"]
                : [],
            NeedsRestorePoint = !skipRestorePoint,
        };

        if (!_confirm(request))
        {
            StatusText = "已取消";
            return false;
        }

        IReadOnlyList<string> confirmed = request.HighRiskModuleLines.Count > 0 ? [row.Id] : [];
        RestorePointPolicy policy = request.SkipRestorePoint
            ? RestorePointPolicy.Skip
            : (row.NeedConfirm ? RestorePointPolicy.Required : RestorePointPolicy.AttemptAndContinueOnFailure);

        bool ok = await RunAsync("应用", () => _hostClient.ApplyAsync([row.Id], confirmed, policy, CurrentUserSid, options))
            .ConfigureAwait(true);
        if (ok && row.Module.NeedsExplorerRestart)
        {
            AppendExplorerRestartNotice();
        }

        return ok;
    }

    /// <summary>
    /// Tells the user that Explorer has to restart before the change is visible. Without this the flow
    /// reads as "点了应用、提示成功、但任务栏一点变化都没有"，也就是像是工具什么都没做。
    /// </summary>
    private void AppendExplorerRestartNotice()
    {
        const string notice = "该模块改的是 Explorer 读取的值，要重启资源管理器才会生效：" +
                              "可在「优化模块」页应用 UI-24（重启资源管理器）。";
        LastResultText = LastResultText + "\n\n" + notice;
        StatusText = LastResultText;
        AppendLog(notice);
    }

    /// <summary>Rolls back one module using the snapshots stored in the transaction journal.</summary>
    public async Task<bool> RollbackModuleAsync(ModuleRow row)
    {
        if (row.IsLocked)
        {
            StatusText = row.ExecuteBlockedReason;
            LastResultFailed = true;
            LastResultText = row.ExecuteBlockedReason;
            return false;
        }

        ExecutionConfirmationRequest request = new()
        {
            Title = "确认回滚",
            Summary = $"将回滚模块 {row.Id} {row.Name}，按账本中记录的原始状态恢复。\n\n" + row.Description,
            HighRiskModuleLines = [],
            NeedsRestorePoint = false,
        };

        if (!_confirm(request))
        {
            StatusText = "已取消";
            return false;
        }

        return await RunAsync("回滚", () => _hostClient.RollbackAsync([row.Id], RestorePointPolicy.Skip, CurrentUserSid));
    }

    /// <summary>
    /// Decides what a profile would execute, without touching the system.
    /// </summary>
    /// <remarks>
    /// Batch rules follow the text interface's: only modules that need no per-item choices and carry no
    /// high-risk confirmation are applied in one go. Everything else is skipped **with the reason shown**,
    /// because a profile that silently ran 3 of its 6 modules would look like it worked.
    /// Skipped modules are never passed to the host, so nothing about them can be half-applied.
    /// </remarks>
    public static ProfileApplyPlan BuildProfilePlan(
        IReadOnlyList<CatalogModule> catalogModules,
        IReadOnlyList<string> moduleIds)
    {
        Dictionary<string, CatalogModule> byId = new(StringComparer.OrdinalIgnoreCase);
        foreach (CatalogModule module in catalogModules)
        {
            byId[module.Id] = module;
        }

        List<CatalogModule> planned = [];
        List<string> skipped = [];
        foreach (string moduleId in moduleIds)
        {
            if (!byId.TryGetValue(moduleId, out CatalogModule? module))
            {
                skipped.Add($"{moduleId}：当前目录中不存在该模块");
                continue;
            }

            string? reason = DescribeSkipReason(module);
            if (reason is not null)
            {
                skipped.Add($"{module.Id} {module.Name}：{reason}");
                continue;
            }

            planned.Add(module);
        }

        bool restarts = planned.Any(static module => module.Operations.Any(
            static operation => string.Equals(operation.Type, "restartExplorer", StringComparison.OrdinalIgnoreCase)));
        bool needsNotice = !restarts && planned.Any(static module => module.NeedsExplorerRestart);
        return new ProfileApplyPlan(planned, skipped, restarts, needsNotice);
    }

    /// <summary>Why a module cannot be part of a one-click batch, or null when it can.</summary>
    private static string? DescribeSkipReason(CatalogModule module)
    {
        if (module.Locked)
        {
            return "按设计不可执行（无法保证完全可逆，引擎会拒绝）";
        }

        if (module.ReadOnly)
        {
            return "只读模块，没有需要应用的变更";
        }

        if (module.NeedConfirm)
        {
            return "高风险，必须单独确认后应用";
        }

        if (module.Operations.Any(static operation => operation.Data.ContainsKey("interactive")))
        {
            return "需要逐项选择（DNS 网卡/服务器或应用清单），请单独应用";
        }

        return null;
    }

    /// <summary>
    /// Applies every module of a profile in one request after a single confirmation.
    /// Modules the engine cannot batch are skipped and named in the result, never silently dropped.
    /// </summary>
    public async Task<bool> ApplyProfileAsync(CatalogProfile profile, IReadOnlyList<CatalogModule> catalogModules)
    {
        ProfileApplyPlan plan = BuildProfilePlan(catalogModules, profile.ModuleIds);
        if (plan.Modules.Count == 0)
        {
            LastResultFailed = true;
            LastResultText = $"该预设里没有可批量应用的模块。\n{string.Join("\n", plan.SkippedLines)}";
            StatusText = LastResultText;
            return false;
        }

        string[] ids = [.. plan.Modules.Select(static module => module.Id)];
        ExecutionConfirmationRequest request = new()
        {
            Title = "确认应用预设",
            Summary = BuildProfileSummary(profile, plan),
            // 高风险模块在上面的计划阶段就已被排除，因此这里没有需要额外确认的模块。
            HighRiskModuleLines = [],
            NeedsRestorePoint = true,
        };

        if (!_confirm(request))
        {
            StatusText = "已取消";
            return false;
        }

        RestorePointPolicy policy = request.SkipRestorePoint
            ? RestorePointPolicy.Skip
            : RestorePointPolicy.AttemptAndContinueOnFailure;

        bool ok = await RunAsync("应用预设", () => _hostClient.ApplyAsync(ids, [], policy, CurrentUserSid, null))
            .ConfigureAwait(true);
        if (!ok)
        {
            return false;
        }

        List<string> notes = [];
        if (plan.SkippedLines.Count > 0)
        {
            notes.Add($"本预设中有 {plan.SkippedLines.Count} 个模块没有批量执行：\n" + string.Join("\n", plan.SkippedLines));
        }

        if (plan.NeedsExplorerRestartNotice)
        {
            notes.Add("这些改动由 Explorer 读取，要重启资源管理器才会看到效果：" +
                      "可在「优化模块」页应用 UI-24（重启资源管理器）。");
        }

        if (notes.Count == 0)
        {
            return true;
        }

        LastResultText = LastResultText + "\n\n" + string.Join("\n\n", notes);
        StatusText = LastResultText;
        AppendLog(string.Join(" ", notes.Select(static note => note.Replace("\n", " "))));
        return true;
    }

    private static string BuildProfileSummary(CatalogProfile profile, ProfileApplyPlan plan)
    {
        List<string> lines =
        [
            $"将按预设「{profile.Name}」应用 {plan.Modules.Count} 个模块：",
            .. plan.Modules.Select(static module => $"· {module.Id} {module.Name}"),
        ];

        if (plan.SkippedLines.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("以下模块不会被执行：");
            lines.AddRange(plan.SkippedLines.Select(static line => $"· {line}"));
        }

        if (plan.IncludesExplorerRestart)
        {
            lines.Add(string.Empty);
            lines.Add("注意：本预设最后一步会重启资源管理器，任务栏与已打开的资源管理器窗口会闪一下再回来。");
        }

        return string.Join("\n", lines);
    }

    private async Task<bool> RunAsync(string verb, Func<Task<EngineOperationOutcome>> operation)
    {
        if (IsBusy)
        {
            return false;
        }

        IsBusy = true;
        ProgressLog.Clear();
        LastResultText = string.Empty;
        LastResultFailed = false;
        StatusText = $"{verb}中…（可能会弹出管理员授权提示）";
        AppendLog($"{verb}请求已提交，等待执行服务响应。");

        try
        {
            EngineOperationOutcome outcome = await operation().ConfigureAwait(true);

            foreach (EngineProgressEvent progress in outcome.Events)
            {
                AppendLog(progress.Message, progress.Level == EngineLogLevel.Error);
            }

            if (outcome.Ok)
            {
                LastResultFailed = false;
                LastResultText = $"{verb}成功。";
                AppendLog(LastResultText);
            }
            else
            {
                LastResultFailed = true;
                LastResultText = $"{verb}失败：{outcome.Message}";
                AppendLog(LastResultText, isError: true);
            }

            StatusText = LastResultText;
            return outcome.Ok;
        }
        catch (Exception exception)
        {
            LastResultFailed = true;
            LastResultText = $"{verb}失败：" + exception.Message;
            AppendLog(LastResultText, isError: true);
            StatusText = LastResultText;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Rolls back several journal transactions by their immutable ids (history page).
    /// Confirms once, then reports per-transaction results so partial failures stay visible.
    /// </summary>
    public async Task<TransactionRollbackOutcome> RollbackTransactionsAsync(IReadOnlyList<string> transactionIds)
    {
        List<ExecutionLogLine> log = [];
        if (transactionIds.Count == 0)
        {
            return new TransactionRollbackOutcome(false, "没有可回滚的记录。", log);
        }

        if (!_hostClient.IsAvailable)
        {
            return new TransactionRollbackOutcome(false, $"未找到执行服务：{_hostClient.HostExecutablePath}", log);
        }

        ExecutionConfirmationRequest request = new()
        {
            Title = "确认批量回滚",
            Summary = $"将按事务 ID 回滚 {transactionIds.Count} 条记录，逐条恢复账本中记录的原始状态。\n\n" +
                      string.Join("\n", transactionIds.Select(static id => $"· {id[..Math.Min(8, id.Length)]}")),
            HighRiskModuleLines = [],
            NeedsRestorePoint = false,
        };

        if (!_confirm(request))
        {
            return new TransactionRollbackOutcome(false, "已取消", log);
        }

        EngineOperationOutcome outcome = await _hostClient
            .RollbackTransactionsAsync(transactionIds, CurrentUserSid)
            .ConfigureAwait(true);
        foreach (EngineProgressEvent progress in outcome.Events)
        {
            log.Add(new ExecutionLogLine
            {
                Text = progress.Message,
                IsError = progress.Level == EngineLogLevel.Error,
            });
        }

        string message = outcome.Ok
            ? $"已回滚 {transactionIds.Count} 条记录。"
            : $"回滚存在失败项：{outcome.Message}";
        log.Add(new ExecutionLogLine { Text = message, IsError = !outcome.Ok });

        LastResultText = message;
        LastResultFailed = !outcome.Ok;
        StatusText = message;
        return new TransactionRollbackOutcome(outcome.Ok, message, log);
    }

    /// <summary>Refreshes the read-only status after a change so the UI reflects the new state.</summary>
    public async Task RefreshStatusAsync(Action<EngineQueryResult<IReadOnlyDictionary<string, JsonElement>>> applyStatus)
    {
        applyStatus(await _apiClient.GetStatusAsync().ConfigureAwait(true));
    }

    private void AppendLog(string text, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        ProgressLog.Add(new ExecutionLogLine { Text = text, IsError = isError });
        OnPropertyChanged(nameof(HasProgressLog));
    }
}
