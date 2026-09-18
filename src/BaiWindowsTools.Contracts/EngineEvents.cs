using System.Text.Json;

namespace BaiWindowsTools.Contracts;

public enum EngineEventType
{
    RequestAccepted,
    RestorePointStarted,
    RestorePointCompleted,
    ModuleStarted,
    ModuleCompleted,
    OperationStarted,
    OperationCompleted,
    Log,
    JournalCommitted,
    CancellationRequested,
    RequestCompleted,
    RequestFailed
}

public enum EngineLogLevel
{
    Trace,
    Debug,
    Information,
    Warning,
    Error,
    Critical
}

public enum EngineErrorCode
{
    None,
    InvalidRequest,
    UnsupportedProtocolVersion,
    Unauthorized,
    CatalogInvalid,
    ModuleNotFound,
    OperationNotFound,
    PreflightBlocked,
    RiskConfirmationRequired,
    RestorePointFailed,
    OperationFailed,
    JournalFailed,
    Cancelled,
    TimedOut,
    InternalError
}

public enum ExecutionStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Skipped,
    Blocked,
    Cancelled,
    PartiallySucceeded,
    RecoveryRequired
}

public sealed record EngineEvent
{
    public int ProtocolVersion { get; init; } = ProtocolConstants.CurrentVersion;

    public required string RequestId { get; init; }

    public required EngineEventType EventType { get; init; }

    /// <summary>UTC timestamp. Serialization validation should call <see cref="EnsureUtc"/> at trust boundaries.</summary>
    public required DateTimeOffset TimestampUtc { get; init; }

    public string? ModuleId { get; init; }

    public string? OperationId { get; init; }

    public EngineLogLevel? Level { get; init; }

    public EngineErrorCode ErrorCode { get; init; }

    public string? Message { get; init; }

    public JsonElement? Data { get; init; }

    public EngineRequestResult? Result { get; init; }

    public void EnsureUtc()
    {
        if (TimestampUtc.Offset != TimeSpan.Zero)
        {
            throw new InvalidOperationException("TimestampUtc must have a zero UTC offset.");
        }
    }
}

public sealed record EngineRequestResult
{
    public required string RequestId { get; init; }

    public required EngineAction Action { get; init; }

    public required ExecutionStatus Status { get; init; }

    public required DateTimeOffset StartedAtUtc { get; init; }

    public required DateTimeOffset CompletedAtUtc { get; init; }

    public EngineErrorCode ErrorCode { get; init; }

    public string? Message { get; init; }

    public bool RebootRequired { get; init; }

    public string? JournalTransactionId { get; init; }

    public List<ModuleResult> ModuleResults { get; init; } = [];

    public JsonElement? Data { get; init; }

    public void EnsureUtc()
    {
        EnsureZeroOffset(StartedAtUtc, nameof(StartedAtUtc));
        EnsureZeroOffset(CompletedAtUtc, nameof(CompletedAtUtc));

        foreach (ModuleResult moduleResult in ModuleResults)
        {
            moduleResult.EnsureUtc();
        }
    }

    private static void EnsureZeroOffset(DateTimeOffset value, string propertyName)
    {
        if (value.Offset != TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{propertyName} must have a zero UTC offset.");
        }
    }
}

public sealed record ModuleResult
{
    public required string ModuleId { get; init; }

    public required ExecutionStatus Status { get; init; }

    public required DateTimeOffset StartedAtUtc { get; init; }

    public required DateTimeOffset CompletedAtUtc { get; init; }

    public EngineErrorCode ErrorCode { get; init; }

    public string? Message { get; init; }

    public bool RebootRequired { get; init; }

    public List<OperationResult> OperationResults { get; init; } = [];

    public void EnsureUtc()
    {
        EnsureZeroOffset(StartedAtUtc, nameof(StartedAtUtc));
        EnsureZeroOffset(CompletedAtUtc, nameof(CompletedAtUtc));

        foreach (OperationResult operationResult in OperationResults)
        {
            operationResult.EnsureUtc();
        }
    }

    private static void EnsureZeroOffset(DateTimeOffset value, string propertyName)
    {
        if (value.Offset != TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{propertyName} must have a zero UTC offset.");
        }
    }
}

public sealed record OperationResult
{
    public required string OperationId { get; init; }

    public required ExecutionStatus Status { get; init; }

    public required DateTimeOffset StartedAtUtc { get; init; }

    public required DateTimeOffset CompletedAtUtc { get; init; }

    public EngineErrorCode ErrorCode { get; init; }

    public string? Message { get; init; }

    public JsonElement? Data { get; init; }

    public void EnsureUtc()
    {
        if (StartedAtUtc.Offset != TimeSpan.Zero || CompletedAtUtc.Offset != TimeSpan.Zero)
        {
            throw new InvalidOperationException("Operation result timestamps must have a zero UTC offset.");
        }
    }
}
