namespace BaiWindowsTools.App.Infrastructure;

/// <summary>Read model of <c>logs/preflight-current.json</c>. Never contains machine-identifying fields.</summary>
public sealed class PreflightReport
{
    public int SchemaVersion { get; init; }

    public string? GeneratedAt { get; init; }

    public string? OsVersion { get; init; }

    public string? PowerShellVersion { get; init; }

    public bool? IsAdministrator { get; init; }

    public PreflightSummary Summary { get; init; } = new();

    public List<PreflightModule> Modules { get; init; } = [];
}

public sealed class PreflightSummary
{
    public int Total { get; init; }

    public int Ready { get; init; }

    public int ReadyWithWarnings { get; init; }

    public int Unsupported { get; init; }

    public int Blocked { get; init; }

    public int Locked { get; init; }

    public List<string> DuplicateIds { get; init; } = [];
}

public sealed class PreflightModule
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string Risk { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public List<PreflightCheck> Checks { get; init; } = [];
}

public sealed class PreflightCheck
{
    public string Level { get; init; } = string.Empty;

    public string Code { get; init; } = string.Empty;

    public string Target { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;
}

/// <summary>Result of loading <c>logs/preflight-current.json</c>; <see cref="Report"/> is null when the file is absent or unreadable.</summary>
public sealed record PreflightLoadResult(PreflightReport? Report, string? Warning)
{
    public bool FileMissing => Report is null && Warning is null;
}

/// <summary>One operation inside a journal transaction, as shown in the history detail panel.</summary>
public sealed class JournalOperation
{
    public string OperationId { get; init; } = string.Empty;

    public string Provider { get; init; } = string.Empty;

    public string Target { get; init; } = string.Empty;

    /// <summary>Normalized lowercase status: applied / reverted / skipped / failed / rollbackfailed.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Engine message, for example 恢复原值: 0 or 原值不存在，已删除新建值.</summary>
    public string Detail { get; init; } = string.Empty;

    public string Error { get; init; } = string.Empty;

    public bool Skipped { get; init; }

    /// <summary>Readable rendering of the captured original value.</summary>
    public string BeforeText { get; init; } = JournalValueFormatter.AbsentText;

    /// <summary>Readable rendering of the value written by this operation (or restored, for rollbacks).</summary>
    public string AfterText { get; init; } = JournalValueFormatter.AbsentText;

    /// <summary>An operation that failed while applying or while rolling back.</summary>
    public bool IsFailure => Status is "failed" or "rollbackfailed";

    public bool IsSkipped => Skipped || Status == "skipped";
}
/// <summary>One unified journal row, mapped from either the legacy top-level array or the v2 transaction list.</summary>
public sealed class JournalEntry
{
    public string ModuleId { get; init; } = string.Empty;

    public string Action { get; init; } = string.Empty;

    public string State { get; init; } = string.Empty;

    public string Timestamp { get; init; } = string.Empty;

    public int OperationCount { get; init; }

    /// <summary>
    /// Per-operation records. Empty for the legacy journal shape that only stored an operation count,
    /// in which case <see cref="OperationCount"/> is the only available detail.
    /// </summary>
    public List<JournalOperation> Operations { get; init; } = [];

    public bool Ok { get; init; } = true;

    public bool Reverted { get; init; }

    /// <summary>
    /// Whether the transaction actually changed anything. An apply whose operations were all skipped
    /// must not be presented as "unreverted work": the engine does not count it either, and offering
    /// a rollback for it would be misleading.
    /// </summary>
    public bool HasChanges { get; init; } = true;

    public string TransactionId { get; init; } = string.Empty;

    public bool IsApply => string.Equals(Action, "apply", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An apply that was cut short: the worker died (killed, reboot, power loss) between the first
    /// recorded operation and the final state write.
    /// </summary>
    public bool IsInterrupted => State is not null &&
        (State.Equals("pending", StringComparison.OrdinalIgnoreCase) ||
         State.Equals("applying", StringComparison.OrdinalIgnoreCase) ||
         State.Equals("rollingback", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether any non-skipped operation was recorded. An interrupted apply only really changed
    /// something if at least one operation was committed before the worker died.
    /// </summary>
    public bool HasRecordedOperations => Operations.Exists(static operation => !operation.IsSkipped);

    /// <summary>
    /// An apply that changed something and has not been rolled back counts as active.
    ///
    /// An interrupted apply counts too: the engine only writes hasChanges when the apply finishes, so
    /// an interrupted record still says false — that field means "this apply never completed", not
    /// "nothing was changed". Refusing to surface it would leave the tool having modified the system
    /// and offering no way back, which is why the engine's own journal treats those states as
    /// recoverable (Test-JournalApplyActive) and this must match it.
    /// </summary>
    public bool IsActiveApply => IsApply && !Reverted &&
                                 !string.Equals(State, "reverted", StringComparison.OrdinalIgnoreCase) &&
                                 (HasChanges || (IsInterrupted && HasRecordedOperations));

    /// <summary>
    /// Operations that failed. A partially applied transaction can still be "not reverted", so this is
    /// what makes such a record findable in the history list instead of looking like a clean apply.
    /// </summary>
    public int FailedOperationCount => Operations.Count(static operation => operation.IsFailure);

    public bool HasFailedOperations => FailedOperationCount > 0;
}

/// <summary>Read model of <c>state/journal.json</c>; always non-null so the UI can render an empty state.</summary>
public sealed class JournalData
{
    /// <summary>"empty" (absent file), "legacy" (top-level array) or "v2" (transactions object).</summary>
    public string FormatKind { get; init; } = "empty";

    public List<JournalEntry> Entries { get; init; } = [];

    public int ActiveApplyCount => Entries.Count(static entry => entry.IsActiveApply);

    public static JournalData Empty { get; } = new();
}

/// <summary>Result of loading <c>state/journal.json</c>. <see cref="Warning"/> is null when the file is absent (normal for a fresh install).</summary>
public sealed record JournalLoadResult(JournalData Data, string? Warning);

/// <summary>Result of loading config/modules.json + config/profiles.json. Failures are non-fatal warnings.</summary>
public sealed record CatalogLoadResult(
    BaiWindowsTools.Contracts.ModuleCatalogDocument? Modules,
    BaiWindowsTools.Contracts.ProfileCatalogDocument? Profiles,
    IReadOnlyList<string> Warnings)
{
    public bool HasWarnings => Warnings.Count > 0;
}
