using System.Text.Json;

namespace BaiWindowsTools.App.Infrastructure;

/// <summary>
/// Builds the redacted preflight export. The payload is composed exclusively from the
/// already-redacted <see cref="PreflightReport"/> read model, so machine-identifying fields
/// ("computer", "user") can never appear in the exported JSON.
/// </summary>
public static class RedactedReportWriter
{
    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BuildJson(PreflightReport report, string? catalogVersion, DateTimeOffset exportedAt)
    {
        object payload = new
        {
            schemaVersion = 1,
            kind = "bai-windows-tools-preflight-report",
            exportedAt = exportedAt.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            catalogVersion,
            redaction = "computer 和 user 字段已按隐私要求移除",
            report.GeneratedAt,
            report.OsVersion,
            isAdministrator = report.IsAdministrator,
            summary = new
            {
                report.Summary.Total,
                report.Summary.Ready,
                report.Summary.ReadyWithWarnings,
                report.Summary.Unsupported,
                report.Summary.Blocked,
                report.Summary.Locked,
                duplicateIds = report.Summary.DuplicateIds,
            },
            modules = report.Modules.Select(static module => new
            {
                module.Id,
                module.Name,
                module.Category,
                module.Risk,
                module.Status,
                checks = module.Checks.Select(static check => new
                {
                    check.Level,
                    check.Code,
                    check.Target,
                    check.Message,
                }),
            }),
        };

        return JsonSerializer.Serialize(payload, s_options);
    }
}
