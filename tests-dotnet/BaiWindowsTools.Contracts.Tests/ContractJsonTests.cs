using System.Text.Json;

namespace BaiWindowsTools.Contracts.Tests;

public sealed class ContractJsonTests
{
    [Fact]
    public void Catalog_round_trip_preserves_versions_chinese_text_and_operation_data()
    {
        CatalogDocument catalog = new()
        {
            SchemaVersion = 2,
            CatalogVersion = "2026.09",
            Categories =
            [
                new CatalogCategory { Id = "REG", Name = "注册表 / 隐私策略", Description = "关闭遥测" }
            ],
            Modules =
            [
                new CatalogModule
                {
                    Id = "REG-01",
                    Name = "遥测关闭",
                    CategoryId = "REG",
                    Description = "保护中文用户隐私",
                    Risk = ModuleRisk.High,
                    NeedConfirm = true,
                    Conditions = JsonSerializer.SerializeToElement(new { buildMin = "10.0.26100" }),
                    Operations =
                    [
                        new CatalogOperation
                        {
                            OperationId = "REG-01.registry.1",
                            Type = "registry",
                            Data = new Dictionary<string, JsonElement>
                            {
                                ["path"] = JsonSerializer.SerializeToElement("HKLM:\\SOFTWARE\\策略"),
                                ["data"] = JsonSerializer.SerializeToElement(0)
                            }
                        }
                    ]
                }
            ],
            Profiles =
            [
                new CatalogProfile
                {
                    Id = "recommended",
                    Name = "综合推荐包",
                    Description = "适合大多数用户",
                    ModuleIds = ["REG-01"]
                }
            ]
        };

        string json = JsonSerializer.Serialize(catalog, ContractJson.Options);
        CatalogDocument? restored = JsonSerializer.Deserialize<CatalogDocument>(json, ContractJson.Options);

        Assert.NotNull(restored);
        Assert.Equal(2, restored.SchemaVersion);
        Assert.Equal("2026.09", restored.CatalogVersion);
        Assert.Equal("注册表 / 隐私策略", restored.Categories[0].Name);
        Assert.Equal("high", JsonDocument.Parse(json).RootElement.GetProperty("modules")[0].GetProperty("risk").GetString());
        Assert.Equal("REG-01.registry.1", restored.Modules[0].Operations[0].OperationId);
        Assert.Equal("HKLM:\\SOFTWARE\\策略", restored.Modules[0].Operations[0].Data["path"].GetString());
        Assert.Equal("综合推荐包", restored.Profiles[0].Name);
    }

    /// <summary>
    /// The module catalog is deserialized with UnmappedMemberHandling.Disallow, so a catalog field the
    /// contract does not know about makes the whole catalog fail to load. This pins the flag the UI uses
    /// to explain that Explorer has to restart before a change becomes visible.
    /// </summary>
    [Fact]
    public void Catalog_reads_needsExplorerRestart_flag()
    {
        const string json = """
        {
          "schemaVersion": 2,
          "catalogVersion": "1.0.0",
          "categories": [{ "id": "UI", "name": "界面与外观" }],
          "modules": [
            { "id": "UI-01", "name": "任务栏图标左对齐", "category": "UI", "risk": "low",
              "desc": "靠左排列", "needsExplorerRestart": true, "ops": [
                { "type": "registry", "operationId": "UI-01.op01", "path": "HKCU:\\Software\\X", "name": "TaskbarAl", "kind": "DWord", "data": 0 } ] },
            { "id": "SYS-01", "name": "详细启动信息", "category": "UI", "risk": "low",
              "desc": "显示步骤", "ops": [] }
          ]
        }
        """;

        CatalogDocument? catalog = JsonSerializer.Deserialize<CatalogDocument>(json, ContractJson.Options);

        Assert.NotNull(catalog);
        Assert.True(catalog.Modules[0].NeedsExplorerRestart, "标记为需要重启资源管理器的模块必须被读出来");
        Assert.False(catalog.Modules[1].NeedsExplorerRestart, "未声明该标志时默认为 false");
        Assert.Equal("UI-01.op01", catalog.Modules[0].Operations[0].OperationId);
    }

    [Fact]
    public void Separate_module_and_profile_catalogs_retain_versions()
    {
        ModuleCatalogDocument modules = new()
        {
            SchemaVersion = 2,
            CatalogVersion = "42",
            Categories = [new CatalogCategory { Id = "MNT", Name = "维护" }]
        };
        ProfileCatalogDocument profiles = new()
        {
            SchemaVersion = 2,
            CatalogVersion = "42",
            Profiles = [new CatalogProfile { Id = "safe", Name = "安全", ModuleIds = ["MNT-01"] }]
        };

        string modulesJson = JsonSerializer.Serialize(modules, ContractJson.Options);
        string profilesJson = JsonSerializer.Serialize(profiles, ContractJson.Options);

        Assert.Equal("42", JsonSerializer.Deserialize<ModuleCatalogDocument>(modulesJson, ContractJson.Options)!.CatalogVersion);
        Assert.Equal("MNT-01", JsonSerializer.Deserialize<ProfileCatalogDocument>(profilesJson, ContractJson.Options)!.Profiles[0].ModuleIds[0]);
    }

    [Fact]
    public void Serializer_options_are_safe_and_case_insensitive()
    {
        const string json = """
            {
              "PROTOCOLVERSION": 1,
              "REQUESTID": "8bca80be-c04c-4ee8-b295-aac1f2494847",
              "ACTION": "getStatus",
              "SESSIONNONCE": "nonce"
            }
            """;

        EngineRequest request = JsonSerializer.Deserialize<EngineRequest>(json, ContractJson.Options)!;

        Assert.Equal(EngineAction.GetStatus, request.Action);
        Assert.Equal(JsonNamingPolicy.CamelCase, ContractJson.Options.PropertyNamingPolicy);
        Assert.True(ContractJson.Options.PropertyNameCaseInsensitive);
        Assert.Equal(ProtocolConstants.MaximumJsonDepth, ContractJson.Options.MaxDepth);
    }

    [Fact]
    public void Unknown_request_member_cannot_introduce_an_arbitrary_command()
    {
        const string json = """
            {
              "protocolVersion": 1,
              "requestId": "8bca80be-c04c-4ee8-b295-aac1f2494847",
              "action": "apply",
              "sessionNonce": "nonce",
              "command": "Remove-Item C:\\\\*"
            }
            """;

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EngineRequest>(json, ContractJson.Options));
        Assert.DoesNotContain(typeof(EngineRequest).GetProperties(), property =>
            property.Name.Contains("Command", StringComparison.OrdinalIgnoreCase) ||
            property.Name.Contains("Script", StringComparison.OrdinalIgnoreCase));
    }
}
