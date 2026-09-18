using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.Tests;

public sealed class AppDataServiceTests
{
    [Fact]
    public async Task LoadCatalog_ReadsVersionedShippedCatalog()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();

        CatalogLoadResult result = await temp.CreateService().LoadCatalogAsync();

        Assert.Empty(result.Warnings);
        Assert.NotNull(result.Modules);
        Assert.NotNull(result.Profiles);
        Assert.Equal(2, result.Modules!.SchemaVersion);
        Assert.Equal("1.0.0", result.Modules.CatalogVersion);
        // 期望值取目录文件里实际定义的模块数与分类数：加/删模块、加分类时这条测试不该失败，
        // 它要守的是「随工具分发的目录被完整读取」这个不变量。
        using JsonDocument catalogDocument = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(temp.RootPath, "config", "modules.json")));
        Assert.Equal(
            catalogDocument.RootElement.GetProperty("categories").GetArrayLength(),
            result.Modules.Categories.Count);
        Assert.Equal(
            catalogDocument.RootElement.GetProperty("modules").GetArrayLength(),
            result.Modules.Modules.Count);
        // 预设数量同样取目录文件里的实际值：增删预设时这条测试不该失败。
        using JsonDocument profilesDocument = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(temp.RootPath, "config", "profiles.json")));
        Assert.Equal(
            profilesDocument.RootElement.GetProperty("profiles").GetArrayLength(),
            result.Profiles!.Profiles.Count);
        Assert.All(result.Modules.Modules, module => Assert.False(string.IsNullOrWhiteSpace(module.Id)));
        Assert.All(result.Modules.Modules.SelectMany(static module => module.Operations),
            operation => Assert.False(string.IsNullOrWhiteSpace(operation.OperationId)));
    }

    [Fact]
    public async Task LoadCatalog_ReportsWarningInsteadOfThrowing_WhenConfigMissing()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();

        CatalogLoadResult result = await temp.CreateService().LoadCatalogAsync();

        Assert.Null(result.Modules);
        Assert.True(result.HasWarnings);
        Assert.Equal(2, result.Warnings.Count);
    }

    [Fact]
    public async Task LoadCatalog_ReportsWarningInsteadOfThrowing_OnMalformedJson()
    {
        using TempContentRoot temp = TempContentRoot.CreateWithRealCatalog();
        File.WriteAllText(Path.Combine(temp.ConfigPath, "modules.json"), "{ this is not json");

        CatalogLoadResult result = await temp.CreateService().LoadCatalogAsync();

        Assert.Null(result.Modules);
        Assert.True(result.HasWarnings);
    }

    [Fact]
    public async Task LoadJournal_ReturnsEmpty_WhenFileAbsent()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        Assert.Null(result.Warning);
        Assert.Equal("empty", result.Data.FormatKind);
        Assert.Empty(result.Data.Entries);
        Assert.Equal(0, result.Data.ActiveApplyCount);
    }

    [Fact]
    public async Task LoadJournal_ParsesLegacyTopLevelArray()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WriteJournal("""
        [
          {
            "module": "REG-13",
            "ts": "2026-09-15 18:19:37",
            "action": "apply",
            "ok": true,
            "reverted": false,
            "ops": [ { "type": "registry", "ok": true } ]
          },
          {
            "module": "REG-10",
            "ts": "2026-09-15 18:20:00",
            "action": "apply",
            "ok": true,
            "reverted": true,
            "ops": [ { "type": "registry", "ok": true } ]
          }
        ]
        """);

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        Assert.Null(result.Warning);
        Assert.Equal("legacy", result.Data.FormatKind);
        Assert.Equal(2, result.Data.Entries.Count);
        Assert.Equal(1, result.Data.ActiveApplyCount);
        Assert.Equal("REG-13", result.Data.Entries[0].ModuleId);
        Assert.Equal("applied", result.Data.Entries[0].State);
        Assert.Equal("reverted", result.Data.Entries[1].State);
        Assert.Equal(1, result.Data.Entries[0].OperationCount);
    }

    [Fact]
    public async Task LoadJournal_ParsesV2TransactionObject()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WriteJournal("""
        {
          "schemaVersion": 2,
          "engineVersion": "2.0.0",
          "catalogVersion": "1.0.0",
          "updatedAt": "2026-09-16T02:00:00Z",
          "transactions": [
            {
              "id": "3f1c1c1a-0000-4000-8000-000000000001",
              "moduleId": "SVC-01",
              "action": "apply",
              "state": "Applied",
              "startedAt": "2026-09-16T02:00:00Z",
              "completedAt": "2026-09-16T02:00:05Z",
              "reverted": false,
              "ops": [
                { "operationId": "SVC-01.op01", "provider": "service", "status": "ok" },
                { "operationId": "SVC-01.op02", "provider": "service", "status": "ok" }
              ]
            }
          ]
        }
        """);

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        Assert.Null(result.Warning);
        Assert.Equal("v2", result.Data.FormatKind);
        JournalEntry entry = Assert.Single(result.Data.Entries);
        Assert.Equal("SVC-01", entry.ModuleId);
        Assert.Equal("Applied", entry.State);
        Assert.Equal(2, entry.OperationCount);
        Assert.True(entry.IsActiveApply);
        Assert.Equal(1, result.Data.ActiveApplyCount);
    }

    [Fact]
    public async Task LoadJournal_ReportsWarningInsteadOfThrowing_OnCorruptFile()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WriteJournal("{ \"schemaVersion\": 2, \"transactions\": [ ");

        JournalLoadResult result = await temp.CreateService().LoadJournalAsync();

        Assert.NotNull(result.Warning);
        Assert.Empty(result.Data.Entries);
    }

    [Fact]
    public async Task LoadPreflight_ReturnsFileMissing_WhenAbsent()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();

        PreflightLoadResult result = await temp.CreateService().LoadPreflightAsync();

        Assert.True(result.FileMissing);
        Assert.Null(result.Warning);
        Assert.Null(result.Report);
    }

    [Fact]
    public async Task LoadPreflight_ParsesSummaryAndModules()
    {
        using TempContentRoot temp = TempContentRoot.CreateEmpty();
        temp.WritePreflight("""
        {
          "schemaVersion": 1,
          "generatedAt": "2026-09-15 19:38:07",
          "computer": "SECRET-PC",
          "user": "secret-user",
          "osVersion": "10.0.26200.0",
          "powershell": "5.1.26100.8115",
          "isAdministrator": true,
          "summary": {
            "total": 51, "ready": 49, "readyWithWarnings": 0,
            "unsupported": 0, "blocked": 0, "locked": 2, "duplicateIds": []
          },
          "modules": [
            {
              "id": "REG-01", "name": "遥测关闭", "category": "REG", "risk": "low", "status": "Ready",
              "checks": [ { "level": "ok", "code": "registry-readable", "target": "HKLM:\\X", "message": "可读取" } ]
            },
            {
              "id": "NET-02", "name": "Winsock 重置", "category": "NET", "risk": "high", "status": "Locked",
              "checks": [ { "level": "locked", "code": "operation-locked", "target": "winsock-reset", "message": "已锁定" } ]
            }
          ]
        }
        """);

        PreflightLoadResult result = await temp.CreateService().LoadPreflightAsync();

        Assert.Null(result.Warning);
        Assert.NotNull(result.Report);
        PreflightReport report = result.Report!;
        Assert.Equal(51, report.Summary.Total);
        Assert.Equal(49, report.Summary.Ready);
        Assert.Equal(2, report.Summary.Locked);
        Assert.True(report.IsAdministrator);
        Assert.Equal(2, report.Modules.Count);
        Assert.Equal("Locked", report.Modules[1].Status);
        Assert.Single(report.Modules[0].Checks);
        Assert.Equal("registry-readable", report.Modules[0].Checks[0].Code);
    }
}
