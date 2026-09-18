using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Infrastructure;

/// <summary>
/// Loads all read-only application data (catalog, profiles, preflight report, journal) off the UI
/// thread. Every method tolerates missing or corrupt files and surfaces problems as warnings
/// instead of throwing, so the shell can never crash on bad JSON.
/// </summary>
public sealed class AppDataService
{
    private static readonly JsonSerializerOptions CatalogJsonOptions = CreateCatalogOptions();

    private readonly ContentRootInfo _root;

    public AppDataService(ContentRootInfo root) => _root = root;

    public ContentRootInfo Root => _root;

    /// <summary>Loads and deserializes the versioned module catalog and profile catalog.</summary>
    public async Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken cancellationToken = default)
    {
        List<string> warnings = [];
        ModuleCatalogDocument? modules = await LoadJsonFileAsync<ModuleCatalogDocument>(
            _root.ModulesPath, "config/modules.json", warnings, cancellationToken).ConfigureAwait(false);
        ProfileCatalogDocument? profiles = await LoadJsonFileAsync<ProfileCatalogDocument>(
            _root.ProfilesPath, "config/profiles.json", warnings, cancellationToken).ConfigureAwait(false);
        return new CatalogLoadResult(modules, profiles, warnings);
    }

    /// <summary>Defensively parses logs/preflight-current.json if it exists.</summary>
    public async Task<PreflightLoadResult> LoadPreflightAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_root.PreflightPath))
        {
            // Absent preflight report is an expected state, not an error; the UI shows a hint instead.
            return new PreflightLoadResult(null, null);
        }

        try
        {
            await using FileStream stream = File.Open(_root.PreflightPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, s_documentOptions, cancellationToken).ConfigureAwait(false);
            return new PreflightLoadResult(ParsePreflight(document.RootElement), null);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new PreflightLoadResult(null, $"logs/preflight-current.json 读取失败：{exception.Message}");
        }
    }

    /// <summary>
    /// Defensively, read-only parses state/journal.json. Supports: absent file, the legacy
    /// top-level array (module/ts/action/ok/reverted/ops) and the v2 object with a
    /// transactions list (id/moduleId/action/state/startedAt/reverted/ops).
    /// </summary>
    public async Task<JournalLoadResult> LoadJournalAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_root.JournalPath))
        {
            return new JournalLoadResult(JournalData.Empty, null);
        }

        try
        {
            await using FileStream stream = File.Open(_root.JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, s_documentOptions, cancellationToken).ConfigureAwait(false);
            return new JournalLoadResult(ParseJournal(document.RootElement), null);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new JournalLoadResult(JournalData.Empty, $"state/journal.json 读取失败：{exception.Message}");
        }
    }

    private static readonly JsonDocumentOptions s_documentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static JsonSerializerOptions CreateCatalogOptions()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return options;
    }

    private static async Task<T?> LoadJsonFileAsync<T>(string path, string label, List<string> warnings, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            if (!File.Exists(path))
            {
                warnings.Add($"{label} 不存在，请检查内容根目录。");
                return null;
            }

            await using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            T? document = await JsonSerializer.DeserializeAsync<T>(stream, CatalogJsonOptions, cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                warnings.Add($"{label} 内容为空或不是有效的 JSON 对象。");
            }

            return document;
        }
        catch (JsonException exception)
        {
            warnings.Add($"{label} 解析失败（schemaVersion 需为 2）：{exception.Message}");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            warnings.Add($"{label} 读取失败：{exception.Message}");
            return null;
        }
    }

    private static PreflightReport ParsePreflight(JsonElement root)
    {
        PreflightSummary summary = new();
        if (TryGetProperty(root, "summary", out JsonElement summaryElement) && summaryElement.ValueKind == JsonValueKind.Object)
        {
            summary = new PreflightSummary
            {
                Total = GetInt32(summaryElement, "total"),
                Ready = GetInt32(summaryElement, "ready"),
                ReadyWithWarnings = GetInt32(summaryElement, "readyWithWarnings"),
                Unsupported = GetInt32(summaryElement, "unsupported"),
                Blocked = GetInt32(summaryElement, "blocked"),
                Locked = GetInt32(summaryElement, "locked"),
                DuplicateIds = GetStringList(summaryElement, "duplicateIds"),
            };
        }

        List<PreflightModule> modules = [];
        if (TryGetProperty(root, "modules", out JsonElement modulesElement) && modulesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement moduleElement in modulesElement.EnumerateArray())
            {
                if (moduleElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                List<PreflightCheck> checks = [];
                if (TryGetProperty(moduleElement, "checks", out JsonElement checksElement) && checksElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement checkElement in checksElement.EnumerateArray())
                    {
                        if (checkElement.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        checks.Add(new PreflightCheck
                        {
                            Level = GetString(checkElement, "level"),
                            Code = GetString(checkElement, "code"),
                            Target = GetString(checkElement, "target"),
                            Message = GetString(checkElement, "message"),
                        });
                    }
                }

                modules.Add(new PreflightModule
                {
                    Id = GetString(moduleElement, "id"),
                    Name = GetString(moduleElement, "name"),
                    Category = GetString(moduleElement, "category"),
                    Risk = GetString(moduleElement, "risk"),
                    Status = GetString(moduleElement, "status"),
                    Checks = checks,
                });
            }
        }

        return new PreflightReport
        {
            SchemaVersion = GetInt32(root, "schemaVersion"),
            GeneratedAt = GetNullableString(root, "generatedAt"),
            OsVersion = GetNullableString(root, "osVersion"),
            PowerShellVersion = GetNullableString(root, "powershell"),
            IsAdministrator = GetNullableBoolean(root, "isAdministrator"),
            Summary = summary,
            Modules = modules,
        };
    }

    private static JournalData ParseJournal(JsonElement root)
    {
        // v2: { schemaVersion, transactions: [ ... ] }
        if (root.ValueKind == JsonValueKind.Object && TryGetProperty(root, "transactions", out JsonElement transactions) && transactions.ValueKind == JsonValueKind.Array)
        {
            List<JournalEntry> entries = [];
            foreach (JsonElement transaction in transactions.EnumerateArray())
            {
                if (transaction.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                bool reverted = GetBoolean(transaction, "reverted");
                string action = GetString(transaction, "action");
                (List<JournalOperation> operations, int operationCount) = ParseOperations(transaction, action);
                entries.Add(new JournalEntry
                {
                    TransactionId = GetString(transaction, "id"),
                    ModuleId = GetString(transaction, "moduleId"),
                    Action = action,
                    State = GetString(transaction, "state"),
                    Timestamp = GetString(transaction, "startedAt"),
                    OperationCount = operationCount,
                    Operations = operations,
                    Ok = GetBoolean(transaction, "ok", defaultValue: true),
                    Reverted = reverted,
                    // 缺失时按“有变更”处理：旧账本没有该字段，宁可保守也不漏掉待回滚项。
                    HasChanges = GetBoolean(transaction, "hasChanges", defaultValue: true),
                });
            }

            return new JournalData { FormatKind = "v2", Entries = entries };
        }

        // Legacy: top-level array of { module, ts, action, ok, reverted, ops }.
        if (root.ValueKind == JsonValueKind.Array)
        {
            List<JournalEntry> entries = [];
            foreach (JsonElement item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                bool ok = GetBoolean(item, "ok", defaultValue: true);
                bool reverted = GetBoolean(item, "reverted");
                string action = GetString(item, "action");
                (List<JournalOperation> operations, int operationCount) = ParseOperations(item, action);
                entries.Add(new JournalEntry
                {
                    ModuleId = GetString(item, "module"),
                    Action = action,
                    State = reverted ? "reverted" : ok ? "applied" : "failed",
                    Timestamp = GetString(item, "ts"),
                    OperationCount = operationCount,
                    Operations = operations,
                    Ok = ok,
                    Reverted = reverted,
                });
            }

            return new JournalData { FormatKind = "legacy", Entries = entries };
        }

        return JournalData.Empty;
    }

    /// <summary>
    /// Parses the <c>ops</c> field of a transaction. "ops" may be a number (early journal shape, no
    /// per-operation detail) or an array of operation objects; both are accepted. The returned count
    /// always matches the journal's own array length so a row never contradicts its detail list.
    /// </summary>
    private static (List<JournalOperation> Operations, int Count) ParseOperations(JsonElement element, string action)
    {
        if (!TryGetProperty(element, "ops", out JsonElement ops))
        {
            return ([], 0);
        }

        if (ops.ValueKind == JsonValueKind.Number)
        {
            return ([], ops.TryGetInt32(out int number) ? number : 0);
        }

        if (ops.ValueKind != JsonValueKind.Array)
        {
            return ([], 0);
        }

        List<JournalOperation> operations = [];
        foreach (JsonElement operation in ops.EnumerateArray())
        {
            if (operation.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string provider = GetString(operation, "provider");
            if (provider.Length == 0)
            {
                provider = GetString(operation, "type");
            }

            bool skipped = GetBoolean(operation, "skipped");
            operations.Add(new JournalOperation
            {
                OperationId = GetString(operation, "operationId"),
                Provider = provider,
                Target = GetString(operation, "target"),
                Status = ResolveOperationStatus(operation, action, skipped),
                Detail = GetString(operation, "detail"),
                Error = GetNullableString(operation, "error") ?? string.Empty,
                Skipped = skipped,
                BeforeText = FormatSnapshot(operation, "before"),
                AfterText = FormatSnapshot(operation, "after"),
            });
        }

        return (operations, ops.GetArrayLength());
    }

    /// <summary>
    /// v2 records carry an explicit status. The legacy array shape only stored ok/skipped, so the same
    /// derivation the engine applies while migrating (Convert-LegacyJournal) is repeated here; otherwise
    /// an old record would lose the distinction between "applied" and "skipped".
    /// </summary>
    private static string ResolveOperationStatus(JsonElement operation, string action, bool skipped)
    {
        string status = GetString(operation, "status").ToLowerInvariant();
        if (status.Length > 0)
        {
            return status;
        }

        if (skipped)
        {
            return "skipped";
        }

        bool ok = GetBoolean(operation, "ok");
        if (!ok)
        {
            return "failed";
        }

        return string.Equals(action, "rollback", StringComparison.OrdinalIgnoreCase) ? "reverted" : "applied";
    }

    private static string FormatSnapshot(JsonElement operation, string name)
        => TryGetProperty(operation, name, out JsonElement snapshot)
            ? JournalValueFormatter.Format(snapshot)
            : JournalValueFormatter.AbsentText;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    private static string GetString(JsonElement element, string name)
        => TryGetProperty(element, name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static string? GetNullableString(JsonElement element, string name)
        => TryGetProperty(element, name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int GetInt32(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement property) || property.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return property.TryGetInt32(out int value) ? value : (int)Math.Round(property.GetDouble());
    }

    private static bool GetBoolean(JsonElement element, string name, bool defaultValue = false)
    {
        if (!TryGetProperty(element, name, out JsonElement property))
        {
            return defaultValue;
        }

        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue,
        };
    }

    private static bool? GetNullableBoolean(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static List<string> GetStringList(JsonElement element, string name)
    {
        List<string> values = [];
        if (TryGetProperty(element, name, out JsonElement property) && property.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in property.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    values.Add(item.GetString() ?? string.Empty);
                }
            }
        }

        return values;
    }
}
