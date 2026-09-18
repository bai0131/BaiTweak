using System.Text;
using System.Text.Json;
using BaiWindowsTools.Contracts;
using BaiWindowsTools.EngineHost;

namespace BaiWindowsTools.EngineHost.Tests;

/// <summary>
/// Integration tests for the checked read-only queries. They run the real PowerShell engine API
/// (engine-api.ps1) from the repository content root, in-process, so no administrator rights and
/// no named pipe are required. Everything asserted here is read-only.
/// </summary>
public sealed class ReadOnlyQueryTests
{
    private const string Nonce = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    private static ContentRoot ResolveRepositoryRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            if (File.Exists(Path.Combine(directory, "config", "modules.json")) &&
                File.Exists(Path.Combine(directory, "engine-api.ps1")))
            {
                Assert.True(ContentRoot.TryValidate(directory, out ContentRoot? root, out string error), error);
                return root!;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new InvalidOperationException("Repository content root was not found from the test output directory.");
    }

    /// <summary>合成根的 ContentRoot（结构与真实根一致，只是目录项多一个合成 locked 模块）。</summary>
    private static ContentRoot ContentRootOf(SyntheticCatalogRoot root)
    {
        Assert.True(ContentRoot.TryValidate(root.RootPath, out ContentRoot? contentRoot, out string error), error);
        return contentRoot!;
    }

    private static byte[] DecodeNonce()    {
        string base64 = Nonce.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
        return Convert.FromBase64String(base64);
    }

    private static string RequestJson(string action) => $$"""
        {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"{{action}}","sessionNonce":"{{Nonce}}"}
        """;

    private static async Task<(bool KeepOpen, List<EngineEvent> Events)> InvokeAsync(EngineSession session, string request)
    {
        await using MemoryStream output = new();
        bool keepOpen = await session.HandleLineAsync(request, output, CancellationToken.None);
        output.Position = 0;
        using StreamReader reader = new(output, Encoding.UTF8);
        List<EngineEvent> events = [];
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.Length > 0)
            {
                events.Add(JsonSerializer.Deserialize<EngineEvent>(line, ContractJson.Options)!);
            }
        }

        return (keepOpen, events);
    }

    private static JsonElement DataOf(List<EngineEvent> events)
    {
        EngineEvent completed = events[^1];
        Assert.Equal(EngineEventType.RequestCompleted, completed.EventType);
        Assert.Equal(ExecutionStatus.Succeeded, completed.Result!.Status);
        return completed.Result!.Data!.Value;
    }

    [Theory]
    [InlineData("getStatus", "catalogVersion")]
    [InlineData("listDnsAdapters", "adapters")]
    [InlineData("listAppxCandidates", "candidates")]
    public async Task ReadOnly_queries_complete_with_expected_payload(string action, string expectedProperty)
    {
        EngineSession session = new(ResolveRepositoryRoot(), DecodeNonce());

        (bool keepOpen, List<EngineEvent> events) = await InvokeAsync(session, RequestJson(action));

        Assert.True(keepOpen);
        Assert.Equal(EngineEventType.RequestAccepted, events[0].EventType);
        JsonElement data = DataOf(events);
        Assert.True(data.TryGetProperty(expectedProperty, out _), $"{action} 应返回 {expectedProperty}");
        Assert.True(data.TryGetProperty("dataLocationMode", out _), $"{action} 应返回数据位置模式");
        Assert.True(data.TryGetProperty("stateDirectory", out _), $"{action} 应返回状态目录");
    }

    [Fact]
    public async Task GetStatus_reports_module_states_and_never_claims_pending_work()
    {
        // 用合成根（真实目录的副本 + 一个合成 locked 模块）：
        // 目录里原本的 NET-02 / MNT-03 已被用户删除（那两个功能不再提供），
        // 若不另造样本，「locked 必须报告为 Locked」这条不变量就再也没有目录级覆盖了。
        using SyntheticCatalogRoot root = SyntheticCatalogRoot.CreateWithLockedModule();
        EngineSession session = new(ContentRootOf(root), DecodeNonce());

        (_, List<EngineEvent> events) = await InvokeAsync(session, RequestJson("getStatus"));

        JsonElement data = DataOf(events);
        Assert.Equal("2.0.0", data.GetProperty("engineVersion").GetString());
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("catalogVersion").GetString()));

        JsonElement modules = data.GetProperty("modules");
        // 期望值取自目录文件里实际定义的模块数，而不是写死的数字：加/删模块时这条不该失败，
        // 它要守的是「GetStatus 覆盖目录中的全部模块」这个不变量。
        using JsonDocument catalog = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(root.RootPath, "config", "modules.json")));
        Assert.Equal(
            catalog.RootElement.GetProperty("modules").GetArrayLength(),
            modules.EnumerateObject().Count());

        // 锁定模块必须报告为 Locked，而不是让调用方以为只是检测失败。
        Assert.Equal("Locked", modules.GetProperty(SyntheticCatalogRoot.LockedModuleId).GetProperty("status").GetString());
        Assert.True(modules.GetProperty(SyntheticCatalogRoot.LockedModuleId).GetProperty("locked").GetBoolean());

        // 只读模块照常检测状态，并额外标注 readOnly。
        JsonElement readOnly = modules.GetProperty("MNT-04");
        Assert.True(readOnly.GetProperty("readOnly").GetBoolean(), "MNT-04 必须报告为只读");
        Assert.NotEqual("Locked", readOnly.GetProperty("status").GetString());

        // 高风险模块必须标注需要确认。
        Assert.True(modules.GetProperty("SVC-02").GetProperty("needConfirm").GetBoolean());

        JsonElement journal = data.GetProperty("journal");
        Assert.True(journal.TryGetProperty("activeApplies", out _));
        Assert.True(journal.TryGetProperty("recoveryRequired", out _));
    }

    [Fact]
    public async Task DnsQuery_returns_adapters_and_catalog_providers()
    {
        EngineSession session = new(ResolveRepositoryRoot(), DecodeNonce());

        (_, List<EngineEvent> events) = await InvokeAsync(session, RequestJson("listDnsAdapters"));

        JsonElement data = DataOf(events);
        JsonElement providers = data.GetProperty("providers");
        Assert.True(providers.GetArrayLength() >= 1, "应返回目录中声明的 DNS 提供商");
        Assert.False(string.IsNullOrWhiteSpace(providers[0].GetProperty("name").GetString()));

        foreach (JsonElement adapter in data.GetProperty("adapters").EnumerateArray())
        {
            Assert.True(adapter.TryGetProperty("interfaceIndex", out _));
            Assert.True(adapter.TryGetProperty("isStaticDns", out _));
        }
    }

    [Fact]
    public async Task AppxCandidates_never_expose_protected_packages()
    {
        EngineSession session = new(ResolveRepositoryRoot(), DecodeNonce());

        (_, List<EngineEvent> events) = await InvokeAsync(session, RequestJson("listAppxCandidates"));

        JsonElement data = DataOf(events);
        Assert.Contains(data.GetProperty("scope").GetString(), new[] { "AllUsers", "CurrentUser" });

        string[] protectedNames =
        [
            "Microsoft.WindowsStore", "Microsoft.WindowsCalculator", "Microsoft.VCLibs.140.00",
            "Microsoft.WindowsNotepad", "Microsoft.WindowsTerminal"
        ];

        foreach (JsonElement candidate in data.GetProperty("candidates").EnumerateArray())
        {
            string name = candidate.GetProperty("name").GetString()!;
            Assert.DoesNotContain(name, protectedNames);
        }
    }

    [Fact]
    public async Task Apply_without_a_module_selection_is_rejected_before_any_work()
    {
        // 这条用例对真实内容根执行，因此必须确保请求在启动执行脚本之前就被拒绝：
        // 未指定模块 → 主机侧校验失败，不会产生任何系统变更。
        EngineSession session = new(ResolveRepositoryRoot(), DecodeNonce());

        (_, List<EngineEvent> events) = await InvokeAsync(session, RequestJson("apply"));

        EngineEvent failure = events[^1];
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Equal(EngineErrorCode.InvalidRequest, failure.ErrorCode);
        Assert.Contains("neither modules nor journal entries", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Apply_of_an_unknown_module_is_rejected_before_any_work()
    {
        EngineSession session = new(ResolveRepositoryRoot(), DecodeNonce());
        string request = """
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"apply","sessionNonce":"NONCE","moduleIds":["NO-SUCH-MODULE"],"confirmedRiskIds":[]}
            """.Replace("NONCE", Nonce, StringComparison.Ordinal);

        (_, List<EngineEvent> events) = await InvokeAsync(session, request);

        EngineEvent failure = events[^1];
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Equal(EngineErrorCode.InvalidRequest, failure.ErrorCode);
        Assert.Contains("unknown module", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Apply_of_a_locked_module_is_rejected_before_any_work()
    {
        // 同 GetStatus：目录里已无 locked 模块，改用合成根里的 locked 模块守「锁定必被拒」。
        using SyntheticCatalogRoot root = SyntheticCatalogRoot.CreateWithLockedModule();
        EngineSession session = new(ContentRootOf(root), DecodeNonce());
        string request = $$"""
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"apply","sessionNonce":"{{Nonce}}","moduleIds":["{{SyntheticCatalogRoot.LockedModuleId}}"],"confirmedRiskIds":["{{SyntheticCatalogRoot.LockedModuleId}}"]}
            """;

        (_, List<EngineEvent> events) = await InvokeAsync(session, request);

        EngineEvent failure = events[^1];
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Contains("locked", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Apply_of_a_high_risk_module_requires_explicit_confirmation()
    {
        EngineSession session = new(ResolveRepositoryRoot(), DecodeNonce());
        string request = """
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"apply","sessionNonce":"NONCE","moduleIds":["SVC-02"],"confirmedRiskIds":[]}
            """.Replace("NONCE", Nonce, StringComparison.Ordinal);

        (_, List<EngineEvent> events) = await InvokeAsync(session, request);

        EngineEvent failure = events[^1];
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Equal(EngineErrorCode.InvalidRequest, failure.ErrorCode);
        Assert.Contains("confirmed explicitly", failure.Message, StringComparison.OrdinalIgnoreCase);
    }
}
