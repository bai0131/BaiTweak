using System.Text;
using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// Tests for the read-only engine client. They point the client at a temporary content root that
/// contains a stub engine-api.ps1, so assertions are deterministic and no real system state is read.
/// </summary>
public sealed class EngineApiClientTests
{
    /// <summary>
    /// Writes a stub engine script that echoes a fixed payload, mirroring the real contract.
    /// The script is written with a UTF-8 BOM on purpose: Windows PowerShell 5.1 decodes BOM-less
    /// files as ANSI, which corrupts the non-ASCII payloads used in these tests.
    /// </summary>
    private static TempContentRoot CreateRootWithStub(string payloadJson, int exitCode = 0)
    {
        TempContentRoot root = TempContentRoot.CreateEmpty();
        string script = $$"""
            param([string]$Action, [string]$OutputPath)
            $payload = @'
            {{payloadJson}}
            '@
            [System.IO.File]::WriteAllText($OutputPath, $payload, (New-Object System.Text.UTF8Encoding($false)))
            exit {{exitCode}}
            """;
        File.WriteAllText(Path.Combine(root.RootPath, "engine-api.ps1"), script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return root;
    }

    private const string StatusPayload = """
        {"engineVersion":"2.0.0","catalogVersion":"1.0.0","isAdministrator":false,
         "journal":{"total":0,"activeApplies":0,"recoveryRequired":0,"path":"C:\\State\\journal.json"},
         "restorePoint":{"available":true,"enabled":true,"lastRestorePoint":null,"detail":""},
         "modules":{"REG-01":{"status":"NotApplied","locked":false,"readOnly":false,"needConfirm":false,"hasPending":false,"conditionMet":true,"conditionNote":""},
                    "NET-02":{"status":"Locked","locked":true,"readOnly":false,"needConfirm":true,"hasPending":false,"conditionMet":true,"conditionNote":""}},
         "dataLocationMode":"programdata","stateDirectory":"C:\\ProgramData\\BaiWindowsTools\\State"}
        """;

    [Fact]
    public void IsAvailable_reflectsScriptPresence()
    {
        using TempContentRoot withScript = CreateRootWithStub(StatusPayload);
        using TempContentRoot without = TempContentRoot.CreateEmpty();

        Assert.True(new EngineApiClient(ContentRootLocator.Resolve(withScript.RootPath)).IsAvailable);
        Assert.False(new EngineApiClient(ContentRootLocator.Resolve(without.RootPath)).IsAvailable);
    }

    [Fact]
    public async Task GetStatus_parses_payload_and_module_states()
    {
        using TempContentRoot root = CreateRootWithStub(StatusPayload);
        EngineApiClient client = new(ContentRootLocator.Resolve(root.RootPath));

        EngineQueryResult<IReadOnlyDictionary<string, JsonElement>> result = await client.GetStatusAsync();

        Assert.True(result.Ok, result.Error);
        Assert.Equal("2.0.0", result.Value!["engineVersion"].GetString());
        Assert.Equal("C:\\ProgramData\\BaiWindowsTools\\State", result.Value!["stateDirectory"].GetString());

        IReadOnlyDictionary<string, ModuleLiveState> states = EngineApiClient.ParseModuleStates(result.Value!);
        Assert.Equal(2, states.Count);
        Assert.Equal("NotApplied", states["REG-01"].Status);
        Assert.False(states["REG-01"].Locked);
        Assert.Equal("Locked", states["NET-02"].Status);
        Assert.True(states["NET-02"].Locked);
        Assert.True(states["NET-02"].NeedConfirm);
    }

    [Fact]
    public async Task GetStatus_reports_engine_error_payload_without_throwing()
    {
        using TempContentRoot root = CreateRootWithStub("""{"action":"GetStatus","ok":false,"error":"boom"}""", exitCode: 3);
        EngineApiClient client = new(ContentRootLocator.Resolve(root.RootPath));

        EngineQueryResult<IReadOnlyDictionary<string, JsonElement>> result = await client.GetStatusAsync();

        Assert.False(result.Ok);
        Assert.Contains("boom", result.Error);
    }

    [Fact]
    public async Task GetStatus_reports_missing_script_instead_of_failing()
    {
        using TempContentRoot root = TempContentRoot.CreateEmpty();
        EngineApiClient client = new(ContentRootLocator.Resolve(root.RootPath));

        EngineQueryResult<IReadOnlyDictionary<string, JsonElement>> result = await client.GetStatusAsync();

        Assert.False(result.Ok);
        Assert.Contains("未找到引擎接口脚本", result.Error);
    }

    [Fact]
    public async Task Dns_adapters_include_non_ascii_names_intact()
    {
        const string payload = """
            {"adapters":[
              {"name":"蓝牙网络连接","description":"Bluetooth PAN","interfaceIndex":6,"status":"Disconnected","isStaticDns":false,"ipv4":[],"ipv6":[]},
              {"name":"以太网","description":"Realtek","interfaceIndex":17,"status":"Up","isStaticDns":true,"ipv4":["192.168.1.1"],"ipv6":[]}],
             "providers":[{"name":"Cloudflare (1.1.1.1 / 1.0.0.1)","servers":["1.1.1.1","1.0.0.1"]}]}
            """;
        using TempContentRoot root = CreateRootWithStub(payload);
        EngineApiClient client = new(ContentRootLocator.Resolve(root.RootPath));

        EngineQueryResult<IReadOnlyList<DnsAdapterInfo>> result = await client.GetDnsAdaptersAsync();

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.Value!.Count);
        Assert.Equal("蓝牙网络连接", result.Value![0].Name);
        Assert.Equal("以太网", result.Value![1].Name);
        Assert.True(result.Value![1].IsStaticDns);
        Assert.Equal("192.168.1.1", Assert.Single(result.Value![1].Ipv4));
    }

    [Fact]
    public async Task Appx_candidates_parse_flags()
    {
        const string payload = """
            {"scope":"CurrentUser","total":2,"candidates":[
              {"name":"Vendor.App.One","packageFamilyName":"Vendor.App.One_abc","backgroundDisabled":true},
              {"name":"Vendor.App.Two","packageFamilyName":"Vendor.App.Two_def","backgroundDisabled":false}]}
            """;
        using TempContentRoot root = CreateRootWithStub(payload);
        EngineApiClient client = new(ContentRootLocator.Resolve(root.RootPath));

        EngineQueryResult<IReadOnlyList<AppxCandidateInfo>> result = await client.GetAppxCandidatesAsync();

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.Value!.Count);
        Assert.True(result.Value![0].BackgroundDisabled);
        Assert.False(result.Value![1].BackgroundDisabled);
    }

    [Fact]
    public void ParseModuleStates_tolerates_missing_modules_map()
    {
        Dictionary<string, JsonElement> empty = new();

        IReadOnlyDictionary<string, ModuleLiveState> states = EngineApiClient.ParseModuleStates(empty);

        Assert.Empty(states);
    }
}
