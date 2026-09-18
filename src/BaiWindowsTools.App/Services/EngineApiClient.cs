using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;

namespace BaiWindowsTools.App.Services;

/// <summary>One adapter row from <c>ListDnsAdapters</c>.</summary>
public sealed record DnsAdapterInfo(
    string Name,
    string Description,
    int InterfaceIndex,
    string Status,
    bool IsStaticDns,
    IReadOnlyList<string> Ipv4,
    IReadOnlyList<string> Ipv6);

/// <summary>One DNS provider declared by the catalog.</summary>
public sealed record DnsProviderInfo(string Name, IReadOnlyList<string> Servers);

/// <summary>One removable AppX candidate.</summary>
public sealed record AppxCandidateInfo(string Name, string PackageFamilyName, bool BackgroundDisabled);

/// <summary>Live per-module state reported by the engine.</summary>
public sealed record ModuleLiveState(
    string Status,
    bool Locked,
    bool ReadOnly,
    bool NeedConfirm,
    bool HasPending,
    bool ConditionMet,
    string ConditionNote);

/// <summary>Result of a read-only engine query; failures are reported, never thrown at the UI.</summary>
public sealed record EngineQueryResult<T>(T? Value, string? Error, string RawPayload)
{
    public bool Ok => Value is not null;
}

/// <summary>
/// Live read-only queries against the PowerShell engine.
/// <para>
/// These run with the calling user's privileges and deliberately do NOT go through the elevated
/// execution host: reading status must not trigger a UAC prompt. Only mutating actions will be
/// routed through the elevated host. Both paths call the same <c>engine-api.ps1</c>, so status
/// logic still has exactly one implementation.
/// </para>
/// <para>
/// Results are exchanged through a UTF-8 file because non-ASCII adapter names break when passed
/// through a console pipe whose code page differs from the writer's.
/// </para>
/// </summary>
public sealed class EngineApiClient
{
    private readonly ContentRootInfo _root;

    public EngineApiClient(ContentRootInfo root) => _root = root;

    public string ScriptPath => Path.Combine(_root.RootPath, "engine-api.ps1");

    public bool IsAvailable => File.Exists(ScriptPath);

    public Task<EngineQueryResult<IReadOnlyDictionary<string, JsonElement>>> GetStatusAsync(CancellationToken cancellationToken = default)
        => RunAsync("GetStatus", ParseObject, cancellationToken);

    public async Task<EngineQueryResult<IReadOnlyList<DnsAdapterInfo>>> GetDnsAdaptersAsync(CancellationToken cancellationToken = default)
    {
        EngineQueryResult<IReadOnlyDictionary<string, JsonElement>> raw = await RunAsync("ListDnsAdapters", ParseObject, cancellationToken)
            .ConfigureAwait(false);
        if (!raw.Ok)
        {
            return new EngineQueryResult<IReadOnlyList<DnsAdapterInfo>>(null, raw.Error, raw.RawPayload);
        }

        try
        {
            List<DnsAdapterInfo> adapters = [];
            if (raw.Value!.TryGetValue("adapters", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in array.EnumerateArray())
                {
                    adapters.Add(new DnsAdapterInfo(
                        GetString(item, "name"),
                        GetString(item, "description"),
                        GetInt(item, "interfaceIndex"),
                        GetString(item, "status"),
                        GetBool(item, "isStaticDns"),
                        GetStringArray(item, "ipv4"),
                        GetStringArray(item, "ipv6")));
                }
            }

            return new EngineQueryResult<IReadOnlyList<DnsAdapterInfo>>(adapters, null, raw.RawPayload);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new EngineQueryResult<IReadOnlyList<DnsAdapterInfo>>(null, "DNS 结果解析失败：" + exception.Message, raw.RawPayload);
        }
    }

    public async Task<EngineQueryResult<IReadOnlyList<AppxCandidateInfo>>> GetAppxCandidatesAsync(CancellationToken cancellationToken = default)
    {
        EngineQueryResult<IReadOnlyDictionary<string, JsonElement>> raw = await RunAsync("ListAppxCandidates", ParseObject, cancellationToken)
            .ConfigureAwait(false);
        if (!raw.Ok)
        {
            return new EngineQueryResult<IReadOnlyList<AppxCandidateInfo>>(null, raw.Error, raw.RawPayload);
        }

        try
        {
            List<AppxCandidateInfo> candidates = [];
            if (raw.Value!.TryGetValue("candidates", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in array.EnumerateArray())
                {
                    candidates.Add(new AppxCandidateInfo(
                        GetString(item, "name"),
                        GetString(item, "packageFamilyName"),
                        GetBool(item, "backgroundDisabled")));
                }
            }

            return new EngineQueryResult<IReadOnlyList<AppxCandidateInfo>>(candidates, null, raw.RawPayload);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new EngineQueryResult<IReadOnlyList<AppxCandidateInfo>>(null, "AppX 结果解析失败：" + exception.Message, raw.RawPayload);
        }
    }

    /// <summary>Extracts the modules map from a GetStatus payload.</summary>
    public static IReadOnlyDictionary<string, ModuleLiveState> ParseModuleStates(IReadOnlyDictionary<string, JsonElement> status)
    {
        Dictionary<string, ModuleLiveState> states = new(StringComparer.OrdinalIgnoreCase);
        if (!status.TryGetValue("modules", out JsonElement modules) || modules.ValueKind != JsonValueKind.Object)
        {
            return states;
        }

        foreach (JsonProperty property in modules.EnumerateObject())
        {
            JsonElement entry = property.Value;
            states[property.Name] = new ModuleLiveState(
                GetString(entry, "status"),
                GetBool(entry, "locked"),
                GetBool(entry, "readOnly"),
                GetBool(entry, "needConfirm"),
                GetBool(entry, "hasPending"),
                GetBool(entry, "conditionMet"),
                GetString(entry, "conditionNote"));
        }

        return states;
    }

    private async Task<EngineQueryResult<T>> RunAsync<T>(
        string action,
        Func<IReadOnlyDictionary<string, JsonElement>, T> projector,
        CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            return new EngineQueryResult<T>(default, $"未找到引擎接口脚本：{ScriptPath}", string.Empty);
        }

        string outputPath = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools-ui-api-{Guid.NewGuid():N}.json");
        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = ResolvePowerShellPath(),
                WorkingDirectory = _root.RootPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            startInfo.ArgumentList.Add("-NoLogo");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(ScriptPath);
            startInfo.ArgumentList.Add("-Action");
            startInfo.ArgumentList.Add(action);
            startInfo.ArgumentList.Add("-OutputPath");
            startInfo.ArgumentList.Add(outputPath);

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动只读查询进程。");

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));

            Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);

            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            if (!File.Exists(outputPath))
            {
                string detail = (await stderr.ConfigureAwait(false)).Trim();
                return new EngineQueryResult<T>(default, $"只读查询 {action} 未产生结果（退出码 {process.ExitCode}）。{detail}", string.Empty);
            }

            string json = await File.ReadAllTextAsync(outputPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.False)
            {
                string detail = document.RootElement.TryGetProperty("error", out JsonElement error)
                    ? error.GetString() ?? "未知错误"
                    : "未知错误";
                return new EngineQueryResult<T>(default, $"只读查询 {action} 失败：{detail}", json);
            }

            Dictionary<string, JsonElement> map = new(StringComparer.OrdinalIgnoreCase);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    map[property.Name] = property.Value.Clone();
                }
            }

            return new EngineQueryResult<T>(projector(map), null, json);
        }
        catch (OperationCanceledException)
        {
            return new EngineQueryResult<T>(default, $"只读查询 {action} 已取消或超时。", string.Empty);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new EngineQueryResult<T>(default, $"只读查询 {action} 失败：{exception.Message}", string.Empty);
        }
        finally
        {
            try
            {
                File.Delete(outputPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseObject(IReadOnlyDictionary<string, JsonElement> map) => map;

    private static string ResolvePowerShellPath()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string path = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(path) ? path : "powershell.exe";
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool GetBool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) &&
           value.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) &&
           value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : 0;

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string name)
    {
        List<string> values = [];
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement array) &&
            array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in array.EnumerateArray())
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
