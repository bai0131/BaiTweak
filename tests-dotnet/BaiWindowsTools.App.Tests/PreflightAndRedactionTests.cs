using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.Tests;

// 说明：这里原本还有 PreflightViewModelTests（5 个用例），随「兼容性预检」页面一起删除了
// （用户 2026-09-18 决定不要那个页面）。预检**数据**通路仍然保留——模块页/自定义页在实时
// 查询不可用时会回落到预检快照，设置页的「导出脱敏报告」也用它，所以下面的
// RedactedReportWriterTests 继续覆盖脱敏逻辑。

public sealed class RedactedReportWriterTests
{
    [Fact]
    public void BuildJson_OmitsMachineIdentifiersAndKeepsDiagnostics()
    {
        PreflightReport report = new()
        {
            SchemaVersion = 1,
            GeneratedAt = "2026-09-15 19:38:07",
            OsVersion = "10.0.26200.0",
            PowerShellVersion = "5.1.26100.8115",
            IsAdministrator = true,
            Summary = new PreflightSummary { Total = 51, Ready = 49, Locked = 2 },
            Modules =
            [
                new PreflightModule
                {
                    Id = "NET-02", Name = "Winsock 重置", Category = "NET", Risk = "high", Status = "Locked",
                    Checks = [new PreflightCheck { Level = "locked", Code = "operation-locked", Target = "winsock-reset", Message = "已锁定" }],
                },
            ],
        };

        string json = RedactedReportWriter.BuildJson(report, "1.0.0", new DateTimeOffset(2026, 9, 16, 3, 0, 0, TimeSpan.FromHours(8)));

        Assert.DoesNotContain("\"computer\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"user\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bai-windows-tools-preflight-report", json);
        Assert.Contains("\"catalogVersion\": \"1.0.0\"", json);
        Assert.Contains("NET-02", json);
        Assert.Contains("operation-locked", json);
        Assert.Contains("\"locked\": 2", json);
    }

    [Fact]
    public void BuildJson_ProducesValidJsonThatOmitsSensitiveSourceFields()
    {
        PreflightReport report = new()
        {
            Summary = new PreflightSummary { Total = 1 },
            Modules = [new PreflightModule { Id = "REG-01", Name = "遥测关闭", Status = "Ready" }],
        };

        string json = RedactedReportWriter.BuildJson(report, null, DateTimeOffset.UtcNow);

        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("computer", out _));
        Assert.False(document.RootElement.TryGetProperty("user", out _));
        Assert.Equal(1, document.RootElement.GetProperty("summary").GetProperty("total").GetInt32());
    }
}
