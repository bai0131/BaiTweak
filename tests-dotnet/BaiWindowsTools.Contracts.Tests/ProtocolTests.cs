using System.Text.Json;

namespace BaiWindowsTools.Contracts.Tests;

public sealed class ProtocolTests
{
    public static TheoryData<EngineAction, string> ActionNames => new()
    {
        { EngineAction.GetCatalog, "getCatalog" },
        { EngineAction.GetStatus, "getStatus" },
        { EngineAction.Preflight, "preflight" },
        { EngineAction.Apply, "apply" },
        { EngineAction.Rollback, "rollback" },
        { EngineAction.CreateRestorePoint, "createRestorePoint" },
        { EngineAction.ListDnsAdapters, "listDnsAdapters" },
        { EngineAction.ListAppxCandidates, "listAppxCandidates" },
        { EngineAction.Cancel, "cancel" }
    };

    [Theory]
    [MemberData(nameof(ActionNames))]
    public void Actions_serialize_as_stable_camel_case_strings(EngineAction action, string expected)
    {
        string json = JsonSerializer.Serialize(action, ContractJson.Options);

        Assert.Equal($"\"{expected}\"", json);
        Assert.Equal(action, JsonSerializer.Deserialize<EngineAction>(json, ContractJson.Options));
    }

    [Fact]
    public void Unknown_action_is_rejected()
    {
        const string json = """
            {
              "protocolVersion": 1,
              "requestId": "8bca80be-c04c-4ee8-b295-aac1f2494847",
              "action": "runArbitraryCommand",
              "sessionNonce": "nonce"
            }
            """;

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EngineRequest>(json, ContractJson.Options));
    }

    [Fact]
    public void Request_round_trip_preserves_structured_options()
    {
        EngineRequest request = ValidRequest() with
        {
            Action = EngineAction.Apply,
            ModuleIds = ["NET-01"],
            ConfirmedRiskIds = ["NET-01"],
            TargetUserSid = "S-1-5-21-1000",
            RestorePointPolicy = RestorePointPolicy.AttemptAndContinueOnFailure,
            Options = new Dictionary<string, JsonElement>
            {
                ["NET-01.dns.1"] = JsonSerializer.SerializeToElement(new { adapterId = "以太网", primary = "1.1.1.1" })
            }
        };

        string json = JsonSerializer.Serialize(request, ContractJson.Options);
        EngineRequest? restored = JsonSerializer.Deserialize<EngineRequest>(json, ContractJson.Options);

        Assert.NotNull(restored);
        Assert.Equal(ProtocolConstants.CurrentVersion, restored.ProtocolVersion);
        Assert.Equal(EngineAction.Apply, restored.Action);
        Assert.Equal(RestorePointPolicy.AttemptAndContinueOnFailure, restored.RestorePointPolicy);
        Assert.Equal("以太网", restored.Options["NET-01.dns.1"].GetProperty("adapterId").GetString());
        Assert.True(EngineRequestValidator.Validate(restored).IsValid);
    }

    [Fact]
    public void Protocol_version_constant_is_used_by_default()
    {
        EngineRequest request = new()
        {
            RequestId = Guid.NewGuid().ToString("D"),
            Action = EngineAction.GetCatalog,
            SessionNonce = "nonce"
        };

        Assert.Equal(1, ProtocolConstants.CurrentVersion);
        Assert.Equal(ProtocolConstants.CurrentVersion, request.ProtocolVersion);
    }

    [Fact]
    public void Validation_rejects_unsupported_protocol()
    {
        RequestValidationResult result = EngineRequestValidator.Validate(ValidRequest() with { ProtocolVersion = 999 });

        Assert.Contains(result.Errors, error => error.Code == RequestValidationError.UnsupportedProtocolVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("8BCA80BEC04C4EE8B295AAC1F2494847")]
    public void Validation_rejects_empty_or_invalid_request_id(string requestId)
    {
        RequestValidationResult result = EngineRequestValidator.Validate(ValidRequest() with { RequestId = requestId });

        Assert.Contains(result.Errors, error => error.Code == RequestValidationError.InvalidRequestId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validation_rejects_missing_nonce(string nonce)
    {
        RequestValidationResult result = EngineRequestValidator.Validate(ValidRequest() with { SessionNonce = nonce });

        Assert.Contains(result.Errors, error => error.Code == RequestValidationError.MissingSessionNonce);
    }

    [Fact]
    public void Validation_rejects_duplicate_module_ids_case_insensitively()
    {
        RequestValidationResult result = EngineRequestValidator.Validate(ValidRequest() with
        {
            ModuleIds = ["REG-01", "reg-01"]
        });

        Assert.Contains(result.Errors, error => error.Code == RequestValidationError.DuplicateModuleId);
    }

    [Fact]
    public void Apply_validation_requires_confirmed_risk_ids_to_be_selected_modules()
    {
        RequestValidationResult result = EngineRequestValidator.Validate(ValidRequest() with
        {
            Action = EngineAction.Apply,
            ModuleIds = ["REG-01"],
            ConfirmedRiskIds = ["REG-12"]
        });

        Assert.Contains(result.Errors, error => error.Code == RequestValidationError.ConfirmedRiskIdNotSelected);
        Assert.Throws<EngineRequestValidationException>(() =>
            EngineRequestValidator.ValidateAndThrow(ValidRequest() with
            {
                Action = EngineAction.Apply,
                ModuleIds = ["REG-01"],
                ConfirmedRiskIds = ["REG-12"]
            }));
    }

    private static EngineRequest ValidRequest() => new()
    {
        RequestId = "8bca80be-c04c-4ee8-b295-aac1f2494847",
        Action = EngineAction.GetStatus,
        SessionNonce = "secure-random-nonce"
    };
}
