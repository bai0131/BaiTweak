using System.Text.Json;

namespace BaiWindowsTools.Contracts.Tests;

public sealed class EngineEventTests
{
    [Fact]
    public void Event_and_nested_result_round_trip()
    {
        DateTimeOffset started = new(2026, 9, 15, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset completed = started.AddSeconds(3);
        string requestId = "8bca80be-c04c-4ee8-b295-aac1f2494847";

        OperationResult operation = new()
        {
            OperationId = "REG-01.registry.1",
            Status = ExecutionStatus.Succeeded,
            StartedAtUtc = started,
            CompletedAtUtc = completed,
            Message = "注册表设置已应用",
            Data = JsonSerializer.SerializeToElement(new { previousValue = 1, currentValue = 0 })
        };
        ModuleResult module = new()
        {
            ModuleId = "REG-01",
            Status = ExecutionStatus.Succeeded,
            StartedAtUtc = started,
            CompletedAtUtc = completed,
            Message = "模块完成",
            OperationResults = [operation]
        };
        EngineRequestResult result = new()
        {
            RequestId = requestId,
            Action = EngineAction.Apply,
            Status = ExecutionStatus.Succeeded,
            StartedAtUtc = started,
            CompletedAtUtc = completed,
            Message = "请求完成",
            JournalTransactionId = "journal-42",
            ModuleResults = [module]
        };
        EngineEvent engineEvent = new()
        {
            RequestId = requestId,
            EventType = EngineEventType.RequestCompleted,
            TimestampUtc = completed,
            Level = EngineLogLevel.Information,
            Message = "所有操作成功",
            Result = result
        };

        string json = JsonSerializer.Serialize(engineEvent, ContractJson.Options);
        EngineEvent? restored = JsonSerializer.Deserialize<EngineEvent>(json, ContractJson.Options);

        Assert.NotNull(restored);
        Assert.Contains("\"eventType\":\"requestCompleted\"", json);
        Assert.Equal(TimeSpan.Zero, restored.TimestampUtc.Offset);
        Assert.Equal("所有操作成功", restored.Message);
        Assert.Equal("注册表设置已应用", restored.Result!.ModuleResults[0].OperationResults[0].Message);
        Assert.Equal(0, restored.Result.ModuleResults[0].OperationResults[0].Data!.Value.GetProperty("currentValue").GetInt32());
        restored.EnsureUtc();
        restored.Result.EnsureUtc();
    }

    [Theory]
    [InlineData(EngineEventType.RequestAccepted)]
    [InlineData(EngineEventType.RestorePointStarted)]
    [InlineData(EngineEventType.RestorePointCompleted)]
    [InlineData(EngineEventType.ModuleStarted)]
    [InlineData(EngineEventType.ModuleCompleted)]
    [InlineData(EngineEventType.OperationStarted)]
    [InlineData(EngineEventType.OperationCompleted)]
    [InlineData(EngineEventType.Log)]
    [InlineData(EngineEventType.JournalCommitted)]
    [InlineData(EngineEventType.CancellationRequested)]
    [InlineData(EngineEventType.RequestCompleted)]
    [InlineData(EngineEventType.RequestFailed)]
    public void Every_event_type_round_trips(EngineEventType eventType)
    {
        EngineEvent value = new()
        {
            RequestId = Guid.NewGuid().ToString("D"),
            EventType = eventType,
            TimestampUtc = DateTimeOffset.UtcNow
        };

        string json = JsonSerializer.Serialize(value, ContractJson.Options);
        EngineEvent? restored = JsonSerializer.Deserialize<EngineEvent>(json, ContractJson.Options);

        Assert.Equal(eventType, restored!.EventType);
    }

    [Fact]
    public void Event_rejects_non_utc_timestamp_at_validation_boundary()
    {
        EngineEvent value = new()
        {
            RequestId = Guid.NewGuid().ToString("D"),
            EventType = EngineEventType.Log,
            TimestampUtc = new DateTimeOffset(2026, 9, 15, 10, 0, 0, TimeSpan.FromHours(8))
        };

        Assert.Throws<InvalidOperationException>(value.EnsureUtc);
    }

    [Fact]
    public void Stable_error_and_status_enums_serialize_as_strings()
    {
        Assert.Equal("\"operationFailed\"", JsonSerializer.Serialize(EngineErrorCode.OperationFailed, ContractJson.Options));
        Assert.Equal("\"recoveryRequired\"", JsonSerializer.Serialize(ExecutionStatus.RecoveryRequired, ContractJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EngineErrorCode>("999", ContractJson.Options));
    }
}
