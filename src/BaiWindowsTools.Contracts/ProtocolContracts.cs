using System.Text.Json;

namespace BaiWindowsTools.Contracts;

public static class ProtocolConstants
{
    public const int CurrentVersion = 1;

    public const int MaximumJsonDepth = 64;
}

public enum EngineAction
{
    GetCatalog,
    GetStatus,
    Preflight,
    Apply,
    Rollback,
    CreateRestorePoint,
    ListDnsAdapters,
    ListAppxCandidates,
    Cancel
}

public enum RestorePointPolicy
{
    Required,
    AttemptAndContinueOnFailure,
    Skip
}

/// <summary>
/// A closed engine command envelope. It contains identifiers and structured data only; it cannot carry scripts or commands.
/// </summary>
public sealed record EngineRequest
{
    public int ProtocolVersion { get; init; } = ProtocolConstants.CurrentVersion;

    public required string RequestId { get; init; }

    public required EngineAction Action { get; init; }

    public List<string> ModuleIds { get; init; } = [];

    public List<string> JournalEntryIds { get; init; } = [];

    /// <summary>Operation options indexed by stable operation ID.</summary>
    public Dictionary<string, JsonElement> Options { get; init; } = new(StringComparer.Ordinal);

    public List<string> ConfirmedRiskIds { get; init; } = [];

    public string? TargetUserSid { get; init; }

    public required string SessionNonce { get; init; }

    public RestorePointPolicy RestorePointPolicy { get; init; } = RestorePointPolicy.Required;
}

public enum RequestValidationError
{
    UnsupportedProtocolVersion,
    InvalidRequestId,
    MissingSessionNonce,
    DuplicateModuleId,
    ConfirmedRiskIdNotSelected
}

public sealed record RequestValidationFailure
{
    public required RequestValidationError Code { get; init; }

    public required string Message { get; init; }
}

public sealed record RequestValidationResult
{
    public List<RequestValidationFailure> Errors { get; init; } = [];

    public bool IsValid => Errors.Count == 0;
}

public static class EngineRequestValidator
{
    public static RequestValidationResult Validate(EngineRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        List<RequestValidationFailure> errors = [];

        if (request.ProtocolVersion != ProtocolConstants.CurrentVersion)
        {
            errors.Add(new RequestValidationFailure
            {
                Code = RequestValidationError.UnsupportedProtocolVersion,
                Message = $"Protocol version {request.ProtocolVersion} is not supported. Expected {ProtocolConstants.CurrentVersion}."
            });
        }

        if (!Guid.TryParseExact(request.RequestId, "D", out Guid requestId) || requestId == Guid.Empty)
        {
            errors.Add(new RequestValidationFailure
            {
                Code = RequestValidationError.InvalidRequestId,
                Message = "RequestId must be a non-empty GUID in D format."
            });
        }

        if (string.IsNullOrWhiteSpace(request.SessionNonce))
        {
            errors.Add(new RequestValidationFailure
            {
                Code = RequestValidationError.MissingSessionNonce,
                Message = "SessionNonce is required."
            });
        }

        HashSet<string> selectedModules = new(StringComparer.OrdinalIgnoreCase);
        foreach (string moduleId in request.ModuleIds)
        {
            if (!selectedModules.Add(moduleId))
            {
                errors.Add(new RequestValidationFailure
                {
                    Code = RequestValidationError.DuplicateModuleId,
                    Message = $"Module ID '{moduleId}' occurs more than once."
                });
            }
        }

        if (request.Action == EngineAction.Apply)
        {
            foreach (string confirmedRiskId in request.ConfirmedRiskIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!selectedModules.Contains(confirmedRiskId))
                {
                    errors.Add(new RequestValidationFailure
                    {
                        Code = RequestValidationError.ConfirmedRiskIdNotSelected,
                        Message = $"Confirmed risk ID '{confirmedRiskId}' is not present in ModuleIds."
                    });
                }
            }
        }

        return new RequestValidationResult { Errors = errors };
    }

    public static void ValidateAndThrow(EngineRequest request)
    {
        RequestValidationResult result = Validate(request);
        if (!result.IsValid)
        {
            throw new EngineRequestValidationException(result.Errors);
        }
    }
}

public sealed class EngineRequestValidationException : Exception
{
    public EngineRequestValidationException(IReadOnlyList<RequestValidationFailure> errors)
        : base(string.Join(" ", errors.Select(static error => error.Message)))
    {
        Errors = errors;
    }

    public IReadOnlyList<RequestValidationFailure> Errors { get; }
}
