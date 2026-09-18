using System.Text;
using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App;

/// <summary>
/// Diagnostic mode (<c>--engine-check</c>): performs one read-only request through the real
/// elevated execution host, proving the runas launch, named pipe, session nonce and host-side
/// validation actually work together. It never modifies the system.
/// <para>
/// This exists because the unit tests use an in-process fake host: the real elevation and pipe
/// plumbing is otherwise unverified, and that is exactly the path a user triggers by clicking Apply.
/// </para>
/// </summary>
/// <summary>
/// Parsed <c>--engine-cycle</c> arguments: the module to cycle, whether its risk is accepted, and
/// the per-operation choices interactive modules require.
/// </summary>
internal sealed record EngineCycleArguments(
    string ModuleId,
    IReadOnlyList<string> ConfirmedRiskIds,
    IReadOnlyDictionary<string, JsonElement> OperationOptions);

internal static class EngineCheck
{
    /// <summary>
    /// Parses <c>&lt;moduleId&gt; [--risk] [--options-file &lt;path&gt;]</c> following the
    /// <c>--engine-cycle</c> flag. Returns false with a reason rather than guessing, so a malformed
    /// option never silently turns into a real system change with the wrong target.
    /// <para>
    /// Options come from a file, never from the command line: they are JSON objects, and passing
    /// them inline gets the quotes eaten by command-line parsing (verified — the app then correctly
    /// rejected the result as invalid JSON). The same reason already forced the engine interface and
    /// the host's own option hand-off to use files.
    /// </para>
    /// </summary>
    internal static bool TryParseCycleArguments(
        IReadOnlyList<string> args,
        int cycleIndex,
        out EngineCycleArguments? parsed,
        out string? error)
    {
        parsed = null;
        error = null;

        if (cycleIndex + 1 >= args.Count || args[cycleIndex + 1].StartsWith("--", StringComparison.Ordinal))
        {
            error = "--engine-cycle 后面必须紧跟模块 ID，例如 --engine-cycle SVC-03";
            return false;
        }

        string moduleId = args[cycleIndex + 1];
        bool riskConfirmed = args.Any(static a => string.Equals(a, "--risk", StringComparison.OrdinalIgnoreCase));
        Dictionary<string, JsonElement> options = new(StringComparer.Ordinal);

        for (int index = cycleIndex + 2; index < args.Count; index++)
        {
            if (!string.Equals(args[index], "--options-file", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (index + 1 >= args.Count)
            {
                error = "--options-file 后面必须紧跟文件路径";
                return false;
            }

            string path = args[++index];
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                Dictionary<string, JsonElement>? read =
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, ContractJson.Options);
                if (read is null)
                {
                    error = $"选项文件 {path} 的内容不是 JSON 对象";
                    return false;
                }

                foreach (KeyValuePair<string, JsonElement> pair in read)
                {
                    options[pair.Key] = pair.Value;
                }
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                error = $"无法读取选项文件 {path}：{exception.Message}";
                return false;
            }
        }

        parsed = new EngineCycleArguments(moduleId, riskConfirmed ? [moduleId] : [], options);
        return true;
    }

    public static async Task<int> RunAsync(ContentRootInfo root, string reportPath)
    {
        StringBuilder report = new();
        report.AppendLine($"contentRoot={root.RootPath}");
        report.AppendLine($"dataLocationMode={root.DataLocationMode}");

        EngineHostClient client = new(root);
        report.AppendLine($"hostPath={client.HostExecutablePath}");
        report.AppendLine($"hostAvailable={client.IsAvailable}");
        if (!client.IsAvailable)
        {
            report.AppendLine("RESULT=FAILED (执行服务不存在)");
            Write(reportPath, report);
            return 1;
        }

        DateTimeOffset started = DateTimeOffset.UtcNow;
        EngineOperationOutcome outcome = await client.GetCatalogAsync().ConfigureAwait(false);
        report.AppendLine($"elapsedMs={(int)(DateTimeOffset.UtcNow - started).TotalMilliseconds}");
        report.AppendLine($"ok={outcome.Ok}");
        report.AppendLine($"status={outcome.Status}");
        report.AppendLine($"errorCode={outcome.ErrorCode}");
        report.AppendLine($"message={outcome.Message}");
        report.AppendLine($"progressEvents={outcome.Events.Count}");
        foreach (EngineProgressEvent progress in outcome.Events)
        {
            report.AppendLine($"  event {progress.EventType}: {progress.Message}");
        }

        if (outcome.Data is { } data)
        {
            report.AppendLine($"dataBytes={JsonSerializer.Serialize(data).Length}");
            if (data.TryGetProperty("modules", out JsonElement modules) && modules.ValueKind == JsonValueKind.Array)
            {
                report.AppendLine($"catalogModules={modules.GetArrayLength()}");
            }

            if (data.TryGetProperty("catalogVersion", out JsonElement version))
            {
                report.AppendLine($"catalogVersion={version.GetString()}");
            }
        }

        report.AppendLine(outcome.Ok ? "RESULT=OK" : "RESULT=FAILED");
        Write(reportPath, report);
        return outcome.Ok ? 0 : 2;
    }

    /// <summary>
    /// Diagnostic mode (<c>--engine-cycle &lt;moduleId&gt; [--risk] [--option &lt;operationId&gt;=&lt;json&gt;]</c>):
    /// runs one real Apply followed by a Rollback through the elevated host, then reports the journal
    /// state. This is the only way to verify the host's mutating branch for real; unit tests
    /// deliberately use stub workers.
    /// <para>
    /// <c>--risk</c> records the explicit risk confirmation the engine requires from high-risk
    /// modules, and <c>--option</c> supplies the choices interactive operations need. Without them
    /// the high-risk and interactive modules could never be verified on a real machine, which is
    /// exactly the set a user is most likely to click: the engine would reject the request instead.
    /// </para>
    /// </summary>
    public static async Task<int> RunCycleAsync(ContentRootInfo root, EngineCycleArguments arguments, string reportPath)
    {
        StringBuilder report = new();
        report.AppendLine($"contentRoot={root.RootPath}");
        report.AppendLine($"moduleId={arguments.ModuleId}");
        report.AppendLine($"riskConfirmed={arguments.ConfirmedRiskIds.Count > 0}");
        report.AppendLine($"operationOptions={arguments.OperationOptions.Count}");
        foreach (KeyValuePair<string, JsonElement> option in arguments.OperationOptions)
        {
            report.AppendLine($"  option {option.Key}={option.Value.GetRawText()}");
        }

        EngineHostClient client = new(root);
        if (!client.IsAvailable)
        {
            report.AppendLine("RESULT=FAILED (执行服务不存在)");
            Write(reportPath, report);
            return 1;
        }

        EngineOperationOutcome apply = await client
            .ApplyAsync([arguments.ModuleId], arguments.ConfirmedRiskIds, RestorePointPolicy.Skip, null,
                arguments.OperationOptions).ConfigureAwait(false);
        Report(report, "APPLY", apply);

        EngineOperationOutcome rollback = await client
            .RollbackAsync([arguments.ModuleId], RestorePointPolicy.Skip, null).ConfigureAwait(false);
        Report(report, "ROLLBACK", rollback);

        string journalPath = Path.Combine(root.StateDirectoryPath, "journal.json");
        if (File.Exists(journalPath))
        {
            using JsonDocument journal = JsonDocument.Parse(await File.ReadAllTextAsync(journalPath).ConfigureAwait(false));
            if (journal.RootElement.TryGetProperty("transactions", out JsonElement transactions))
            {
                report.AppendLine($"journalTransactions={transactions.GetArrayLength()}");
                foreach (JsonElement transaction in transactions.EnumerateArray())
                {
                    string id = transaction.TryGetProperty("id", out JsonElement idElement)
                        ? (idElement.GetString() ?? string.Empty)[..8]
                        : "unknown";
                    string state = transaction.TryGetProperty("state", out JsonElement stateElement)
                        ? stateElement.GetString() ?? string.Empty
                        : string.Empty;
                    string action = transaction.TryGetProperty("action", out JsonElement actionElement)
                        ? actionElement.GetString() ?? string.Empty
                        : string.Empty;
                    report.AppendLine($"  tx {id} action={action} state={state}");
                }
            }
        }

        // 只读模块与空操作模块不会产生任何变更，账本里因此没有可回滚的记录，回滚会如实回一句
        // “账本中没有该模块的未还原 Apply 记录”。那不是失败：本轮本来就没有东西需要回滚。
        // 不区分这一点，每次对只读模块跑诊断都会得到一个需要人工解释的 FAILED。
        bool noRollbackNeeded = apply.Ok && !rollback.Ok && !HasUnrevertedApply(root, arguments.ModuleId);
        if (noRollbackNeeded)
        {
            report.AppendLine("note=本次 Apply 没有产生需要回滚的变更（只读或空操作模块），因此不存在回滚事务");
        }

        bool ok = apply.Ok && (rollback.Ok || noRollbackNeeded);
        report.AppendLine(ok ? "RESULT=OK" : "RESULT=FAILED");
        Write(reportPath, report);
        return ok ? 0 : 2;
    }

    /// <summary>
    /// True when the journal still holds an unreverted apply for the module — i.e. the module really
    /// did change something and a rollback is both possible and expected.
    /// </summary>
    private static bool HasUnrevertedApply(ContentRootInfo root, string moduleId)
    {
        string journalPath = Path.Combine(root.StateDirectoryPath, "journal.json");
        if (!File.Exists(journalPath))
        {
            return false;
        }

        using JsonDocument journal = JsonDocument.Parse(File.ReadAllText(journalPath));
        if (!journal.RootElement.TryGetProperty("transactions", out JsonElement transactions))
        {
            return false;
        }

        foreach (JsonElement transaction in transactions.EnumerateArray())
        {
            string action = transaction.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? "" : "";
            string module = transaction.TryGetProperty("moduleId", out JsonElement m) ? m.GetString() ?? "" : "";
            string state = transaction.TryGetProperty("state", out JsonElement s) ? s.GetString() ?? "" : "";
            bool reverted = transaction.TryGetProperty("reverted", out JsonElement r) && r.ValueKind == JsonValueKind.True;
            bool hasChanges = transaction.TryGetProperty("hasChanges", out JsonElement h) && h.ValueKind == JsonValueKind.True;
            if (action == "apply" && module == moduleId && !reverted && state != "Failed" && (state != "Applied" || hasChanges))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Diagnostic mode (<c>--engine-rollback-all</c>): rolls back every unreverted apply transaction
    /// through the elevated host using their immutable ids, then reports the journal. This exercises
    /// exactly the path the history page uses.
    /// </summary>
    public static async Task<int> RunRollbackAllAsync(ContentRootInfo root, string reportPath)
    {
        StringBuilder report = new();
        report.AppendLine($"contentRoot={root.RootPath}");
        EngineHostClient client = new(root);
        if (!client.IsAvailable)
        {
            report.AppendLine("RESULT=FAILED (执行服务不存在)");
            Write(reportPath, report);
            return 1;
        }

        List<string> ids = ReadUnrevertedTransactionIds(root);
        report.AppendLine($"unrevertedTransactions={ids.Count}");
        if (ids.Count == 0)
        {
            report.AppendLine("RESULT=OK (没有待回滚事务)");
            Write(reportPath, report);
            return 0;
        }

        foreach (string id in ids)
        {
            report.AppendLine($"  pending {id}");
        }

        EngineOperationOutcome outcome = await client.RollbackTransactionsAsync(ids, null).ConfigureAwait(false);
        Report(report, "ROLLBACK-BATCH", outcome);

        report.AppendLine("journalAfter:");
        foreach (string line in DescribeJournal(root))
        {
            report.AppendLine("  " + line);
        }

        List<string> remaining = ReadUnrevertedTransactionIds(root);
        report.AppendLine($"unrevertedAfter={remaining.Count}");
        bool ok = outcome.Ok && remaining.Count == 0;
        report.AppendLine(ok ? "RESULT=OK" : "RESULT=FAILED");
        Write(reportPath, report);
        return ok ? 0 : 2;
    }

    private static List<string> ReadUnrevertedTransactionIds(ContentRootInfo root)
    {
        List<string> ids = [];
        string journalPath = Path.Combine(root.StateDirectoryPath, "journal.json");
        if (!File.Exists(journalPath))
        {
            return ids;
        }

        using JsonDocument journal = JsonDocument.Parse(File.ReadAllText(journalPath));
        if (!journal.RootElement.TryGetProperty("transactions", out JsonElement transactions))
        {
            return ids;
        }

        foreach (JsonElement transaction in transactions.EnumerateArray())
        {
            string action = transaction.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? "" : "";
            string state = transaction.TryGetProperty("state", out JsonElement s) ? s.GetString() ?? "" : "";
            bool reverted = transaction.TryGetProperty("reverted", out JsonElement r) && r.ValueKind == JsonValueKind.True;
            if (action == "apply" && !reverted && state is "Applied" or "RecoveryRequired" or "RollingBack" &&
                transaction.TryGetProperty("id", out JsonElement id))
            {
                string value = id.GetString() ?? string.Empty;
                if (!string.IsNullOrEmpty(value))
                {
                    ids.Add(value);
                }
            }
        }

        return ids;
    }

    private static IEnumerable<string> DescribeJournal(ContentRootInfo root)
    {
        string journalPath = Path.Combine(root.StateDirectoryPath, "journal.json");
        if (!File.Exists(journalPath))
        {
            yield break;
        }

        using JsonDocument journal = JsonDocument.Parse(File.ReadAllText(journalPath));
        if (!journal.RootElement.TryGetProperty("transactions", out JsonElement transactions))
        {
            yield break;
        }

        foreach (JsonElement transaction in transactions.EnumerateArray())
        {
            string raw = transaction.TryGetProperty("id", out JsonElement i) ? i.GetString() ?? "?" : "?";
            string id = raw[..Math.Min(8, raw.Length)];
            string module = transaction.TryGetProperty("moduleId", out JsonElement m) ? m.GetString() ?? "" : "";
            string action = transaction.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? "" : "";
            string state = transaction.TryGetProperty("state", out JsonElement s) ? s.GetString() ?? "" : "";
            yield return $"{id} module={module} action={action} state={state}";
        }
    }

    private static void Report(StringBuilder report, string phase, EngineOperationOutcome outcome)
    {
        report.AppendLine($"{phase}: ok={outcome.Ok} status={outcome.Status} errorCode={outcome.ErrorCode}");
        if (!string.IsNullOrEmpty(outcome.Message))
        {
            report.AppendLine($"  message={outcome.Message}");
        }

        report.AppendLine($"  progressEvents={outcome.Events.Count}");
        foreach (EngineProgressEvent progress in outcome.Events)
        {
            report.AppendLine($"    {progress.EventType}: {progress.Message}");
        }
    }

    private static void Write(string reportPath, StringBuilder report)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
        }
        catch (IOException)
        {
        }
    }
}
