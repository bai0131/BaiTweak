using System.Globalization;
using System.Windows.Input;
using System.Collections.ObjectModel;
using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>One operation inside the selected transaction, shown in the history detail panel.</summary>
public sealed class OperationRow
{
    public required JournalOperation Operation { get; init; }

    /// <summary>Direction of the owning transaction, so the change column can be labelled honestly.</summary>
    public required bool IsRollback { get; init; }

    public string StatusText => Operation.Status switch
    {
        "applied" => "已应用",
        "reverted" => "已还原",
        "skipped" => "已跳过",
        "failed" => "失败",
        "rollbackfailed" => "回滚失败",
        "pending" => "待执行",
        _ => string.IsNullOrEmpty(Operation.Status) ? "未知" : Operation.Status,
    };

    public bool IsFailure => Operation.IsFailure;

    public bool IsSkipped => Operation.IsSkipped;

    public string OperationIdText => string.IsNullOrWhiteSpace(Operation.OperationId) ? "无 operationId" : Operation.OperationId;

    public string ProviderText => string.IsNullOrWhiteSpace(Operation.Provider) ? string.Empty : Operation.Provider;

    public string TargetText => string.IsNullOrWhiteSpace(Operation.Target) ? "（未记录目标）" : Operation.Target;

    /// <summary>
    /// "写入：原值 → 新值" for applies and "还原：回滚前 → 回滚后" for rollbacks. Both directions are
    /// shown as recorded: the journal swaps before/after when a rollback writes the snapshot back.
    /// </summary>
    public string ChangeText
    {
        get
        {
            if (Operation.BeforeText == JournalValueFormatter.AbsentText &&
                Operation.AfterText == JournalValueFormatter.AbsentText)
            {
                return string.Empty;
            }

            return $"{(IsRollback ? "还原" : "写入")}：{Operation.BeforeText} → {Operation.AfterText}";
        }
    }

    public bool HasChangeText => ChangeText.Length > 0;

    /// <summary>Engine message; a failure shows its error because that is the actionable part.</summary>
    public string DetailText => Operation.Error.Length > 0
        ? $"错误：{Operation.Error}"
        : Operation.Detail;

    public bool HasDetailText => DetailText.Length > 0;
}

/// <summary>Display row for one journal transaction.</summary>
public sealed class JournalRow : ObservableObject
{
    private bool _isSelected;

    public required JournalEntry Entry { get; init; }

    /// <summary>Per-operation detail; empty for legacy records that only stored an operation count.</summary>
    public IReadOnlyList<OperationRow> Operations { get; init; } = [];

    public bool HasOperations => Operations.Count > 0;

    public int FailedOperationCount => Entry.FailedOperationCount;

    public bool HasFailedOperations => Entry.HasFailedOperations;

    public string FailureText => FailedOperationCount == 0 ? string.Empty : $"{FailedOperationCount} 项失败";

    public string ModuleId => Entry.ModuleId;

    public string ActionText => Entry.IsApply ? "应用" : "回滚";

    /// <summary>不可变事务 ID；旧版数组账本没有该字段，因此为空。</summary>
    public string TransactionId => Entry.TransactionId;

    public string StateText => Entry.State?.ToLowerInvariant() switch
    {
        "applied" => "已应用",
        "pending" => "待提交",
        "applying" => "应用中",
        "rollingback" => "回滚中",
        "reverted" => "已还原",
        "recoveryrequired" => "需要恢复",
        "failed" => "失败",
        _ => string.IsNullOrEmpty(Entry.State) ? "未知" : Entry.State,
    };

    /// <summary>
    /// 账本时间是 ISO-8601 UTC；审计列表是给人看的，因此按本地时间显示。
    /// 旧版记录存的本来就是本地文本，无法解析时原样显示，不做猜测。
    /// </summary>
    public string TimestampText
    {
        get
        {
            if (string.IsNullOrEmpty(Entry.Timestamp))
            {
                return "-";
            }

            return DateTimeOffset.TryParse(Entry.Timestamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out DateTimeOffset parsed)
                ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : Entry.Timestamp;
        }
    }

    public string OperationCountText => Entry.OperationCount > 0 ? $"{Entry.OperationCount} 项操作" : "无操作记录";

    /// <summary>An apply that has not been rolled back yet (including one that was interrupted).</summary>
    public bool IsActive => Entry.IsActiveApply;

    /// <summary>Apply that was cut short, so the user sees "中断待恢复" rather than "未还原".</summary>
    public bool IsInterrupted => Entry.IsInterrupted;

    public string ActiveText => IsActive ? (IsInterrupted ? "中断待恢复" : "未还原") : string.Empty;

    /// <summary>
    /// Only an unreverted apply with a transaction id can be rolled back. Legacy array journals
    /// have no id, so they are explicitly not selectable rather than silently skipped.
    /// </summary>
    public bool CanRollback => IsActive && !string.IsNullOrEmpty(TransactionId);

    public string RollbackHint => CanRollback
        ? IsInterrupted
            ? "该 Apply 被中断，回滚会按已记录的操作逐项还原"
            : string.Empty
        : IsActive
            ? "旧版账本记录没有事务 ID，无法按事务回滚"
            : "该记录无需回滚";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>
/// History page. Shows the transaction journal and lets the user roll back selected transactions
/// by their immutable ids; the actual work is delegated so this view model stays testable.
/// </summary>
public sealed class HistoryViewModel : ViewModelBase
{
    private readonly Func<IReadOnlyList<string>, Task<TransactionRollbackOutcome>>? _rollback;

    private bool _isEmpty = true;
    private string _summary = string.Empty;
    private string _formatText = string.Empty;
    private bool _isBusy;
    private string _statusText = string.Empty;
    private string _lastResultText = string.Empty;
    private bool _lastResultFailed;
    private JournalRow? _selectedEntry;

    public HistoryViewModel(Func<IReadOnlyList<string>, Task<TransactionRollbackOutcome>>? rollback = null)
    {
        _rollback = rollback;
        SelectAllActiveCommand = new RelayCommand(SelectAllActive, () => Entries.Any(static row => row.CanRollback));
        ClearSelectionCommand = new RelayCommand(ClearSelection, () => Entries.Any(static row => row.IsSelected));
        RollbackSelectedCommand = new AsyncRelayCommand(RollbackSelectedAsync,
            () => !IsBusy && _rollback is not null && SelectedTransactionIds().Count > 0);
    }

    public ObservableCollection<JournalRow> Entries { get; } = [];

    public ObservableCollection<ExecutionLogLine> ProgressLog { get; } = [];

    public ICommand SelectAllActiveCommand { get; }

    public ICommand ClearSelectionCommand { get; }

    public ICommand RollbackSelectedCommand { get; }

    public bool IsEmpty
    {
        get => _isEmpty;
        private set => SetProperty(ref _isEmpty, value);
    }

    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    public string FormatText
    {
        get => _formatText;
        private set => SetProperty(ref _formatText, value);
    }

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

    public bool HasProgressLog => ProgressLog.Count > 0;

    /// <summary>Row whose per-operation detail is shown below the list.</summary>
    public JournalRow? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (SetProperty(ref _selectedEntry, value))
            {
                OnPropertyChanged(nameof(SelectedOperations));
                OnPropertyChanged(nameof(HasSelectedOperations));
                OnPropertyChanged(nameof(SelectedDetailTitle));
                OnPropertyChanged(nameof(DetailHint));
            }
        }
    }

    public IReadOnlyList<OperationRow> SelectedOperations => SelectedEntry?.Operations ?? [];

    public bool HasSelectedOperations => SelectedOperations.Count > 0;

    public string SelectedDetailTitle => SelectedEntry is null
        ? string.Empty
        : $"{SelectedEntry.ModuleId} · {SelectedEntry.ActionText} · {SelectedEntry.StateText} · {SelectedEntry.TimestampText}";

    /// <summary>Explains what the detail panel is showing, including why it may be empty.</summary>
    public string DetailHint => SelectedEntry is null
        ? Entries.Count == 0
            ? "尚无变更记录，因此也没有可查看的操作明细。"
            : "在上表中选择一条记录，即可查看该事务逐操作的原值、目标与结果。"
        : "该记录没有逐操作明细（旧版账本只保存操作条数，或该模块为只读）。";

    /// <summary>Rollback goes through the elevated execution service; each entry uses its own transaction id.</summary>
    public string InteractionNotice =>
        "勾选要回滚的记录后点「回滚选中项」。每条记录按自己的事务 ID 精确还原，不依赖模块当前顺序；" +
        "选中任意一条可在下方查看该项事务的逐操作明细。";

    public void Initialize(JournalData journal)
    {
        // 记录被整体替换，旧的选中行已经不在列表里，必须先清空，否则明细面板会指向已消失的对象。
        SelectedEntry = null;
        Entries.Clear();

        foreach (JournalEntry entry in journal.Entries)
        {
            Entries.Add(new JournalRow
            {
                Entry = entry,
                Operations = [.. entry.Operations.Select(operation => new OperationRow
                {
                    Operation = operation,
                    IsRollback = !entry.IsApply,
                })],
            });
        }

        IsEmpty = Entries.Count == 0;
        FormatText = journal.FormatKind switch
        {
            "v2" => "账本格式：v2 事务日志",
            "legacy" => "账本格式：旧版数组（无事务 ID，无法按事务回滚）",
            _ => "账本格式：尚未生成",
        };

        Summary = IsEmpty
            ? "尚无变更记录，state/journal.json 会在首次执行优化后生成。"
            : $"共 {Entries.Count} 条记录，其中 {journal.ActiveApplyCount} 项尚未还原。{BuildFailureSummary()}{BuildInterruptedSummary()}";

        OnPropertyChanged(nameof(HasProgressLog));
        // 明细提示同时取决于“有没有记录”和“有没有选中行”，这里也要刷新。
        OnPropertyChanged(nameof(DetailHint));
    }

    /// <summary>
    /// 含失败操作的事务单独点名：这类记录可能已经是“部分应用”，靠状态列不容易一眼看出。
    /// </summary>
    private string BuildFailureSummary()
    {
        int failed = Entries.Count(static row => row.HasFailedOperations);
        return failed == 0 ? string.Empty : $" 另有 {failed} 条记录含失败操作，选中后可查看明细。";
    }

    /// <summary>
    /// 中断的 Apply 单独点名：这种记录状态是“应用中/待提交”，看起来像是正在跑，但工作进程
    /// 早就没了，系统可能已经被改过一部分，用户需要知道可以勾选回滚。
    /// </summary>
    private string BuildInterruptedSummary()
    {
        int interrupted = Entries.Count(static row => row.IsInterrupted && row.CanRollback);
        return interrupted == 0 ? string.Empty : $" 其中 {interrupted} 条 Apply 被中断，勾选后回滚即可还原已记录的操作。";
    }

    /// <summary>Transaction ids of the selected rows, in journal order.</summary>
    public IReadOnlyList<string> SelectedTransactionIds()
        => [.. Entries.Where(static row => row.IsSelected && row.CanRollback).Select(static row => row.TransactionId)];

    private void SelectAllActive()
    {
        foreach (JournalRow row in Entries)
        {
            row.IsSelected = row.CanRollback;
        }

        OnSelectionChanged();
    }

    private void ClearSelection()
    {
        foreach (JournalRow row in Entries)
        {
            row.IsSelected = false;
        }

        OnSelectionChanged();
    }

    /// <summary>Called by the shell when the user toggles a row, so command availability refreshes.</summary>
    public void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedCountText));
    }

    public bool HasSelection => Entries.Any(static row => row.IsSelected);

    public string SelectedCountText
    {
        get
        {
            int count = SelectedTransactionIds().Count;
            return count == 0 ? "未选中任何可回滚记录" : $"已选中 {count} 条可回滚记录";
        }
    }

    private async Task RollbackSelectedAsync()
    {
        if (_rollback is null)
        {
            return;
        }

        IReadOnlyList<string> ids = SelectedTransactionIds();
        if (ids.Count == 0)
        {
            return;
        }

        IsBusy = true;
        ProgressLog.Clear();
        LastResultText = string.Empty;
        LastResultFailed = false;
        StatusText = $"正在回滚 {ids.Count} 条记录…（可能会弹出管理员授权提示）";
        AppendLog($"回滚请求已提交，共 {ids.Count} 条事务。");

        try
        {
            TransactionRollbackOutcome outcome = await _rollback(ids).ConfigureAwait(true);
            foreach (ExecutionLogLine line in outcome.Log)
            {
                ProgressLog.Add(line);
            }

            OnPropertyChanged(nameof(HasProgressLog));
            LastResultFailed = !outcome.Ok;
            LastResultText = outcome.Message;
            StatusText = outcome.Message;
            AppendLog(outcome.Message, isError: !outcome.Ok);
        }
        catch (Exception exception)
        {
            LastResultFailed = true;
            LastResultText = "回滚失败：" + exception.Message;
            StatusText = LastResultText;
            AppendLog(LastResultText, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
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

/// <summary>Result of a batch rollback, produced by the execution coordinator.</summary>
public sealed record TransactionRollbackOutcome(bool Ok, string Message, IReadOnlyList<ExecutionLogLine> Log);
