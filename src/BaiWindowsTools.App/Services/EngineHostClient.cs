using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Services;

/// <summary>One progress event forwarded from the execution host.</summary>
public sealed record EngineProgressEvent(EngineEventType EventType, EngineLogLevel Level, string Message, string? ModuleId);

/// <summary>Result of a mutating request.</summary>
public sealed record EngineOperationOutcome(
    bool Ok,
    ExecutionStatus Status,
    JsonElement? Data,
    string? ErrorCode,
    string? Message,
    IReadOnlyList<EngineProgressEvent> Events);

/// <summary>
/// Launches the elevated execution host and talks to it over a named pipe.
/// <para>
/// Elevation is requested only when a request is actually made: the host manifest requires
/// administrator, so the UAC prompt appears here and never at application start. The pipe name and
/// session nonce are generated per request; the nonce is passed on the command line and repeated in
/// the first message, so another local process cannot drive the elevated worker.
/// </para>
/// </summary>
public sealed class EngineHostClient
{
    private readonly ContentRootInfo _root;
    private readonly Func<string, IReadOnlyList<string>, Task<int>> _hostRunner;

    public EngineHostClient(ContentRootInfo root)
        : this(root, RunHostAsync)
    {
    }

    /// <summary>Test seam: lets a test supply its own host launcher instead of a real elevated process.</summary>
    internal EngineHostClient(ContentRootInfo root, Func<string, IReadOnlyList<string>, Task<int>> hostRunner)
    {
        _root = root;
        _hostRunner = hostRunner;
    }

    private const string HostFileName = "BaiWindowsTools.EngineHost.exe";

    /// <summary>
    /// Resolves the execution host. An installed deployment keeps it in <c>engine\</c> next to the
    /// application; a source tree keeps the published output under <c>publish\engine\</c>. Both
    /// candidates live inside the content root, so the app never reaches outside its own installation.
    /// </summary>
    public string HostExecutablePath
    {
        get
        {
            foreach (string relative in new[]
                     {
                         Path.Combine("engine", HostFileName),
                         Path.Combine("publish", "engine", HostFileName),
                     })
            {
                string candidate = Path.Combine(_root.RootPath, relative);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(_root.RootPath, "engine", HostFileName);
        }
    }

    public bool IsAvailable => File.Exists(HostExecutablePath);

    /// <summary>
    /// Applies a set of modules. <paramref name="confirmedRiskIds"/> must list every high-risk module
    /// the user explicitly accepted; the host rejects the request otherwise.
    /// </summary>
    /// <summary>
    /// Applies a set of modules. <paramref name="confirmedRiskIds"/> must list every high-risk module
    /// the user explicitly accepted; the host rejects the request otherwise.
    /// <paramref name="operationOptions"/> supplies the choices interactive operations need
    /// (DNS adapter + servers, AppX package names), keyed by operationId.
    /// </summary>
    public Task<EngineOperationOutcome> ApplyAsync(
        IReadOnlyList<string> moduleIds,
        IReadOnlyList<string> confirmedRiskIds,
        RestorePointPolicy restorePointPolicy,
        string? targetUserSid,
        IReadOnlyDictionary<string, JsonElement>? operationOptions = null,
        CancellationToken cancellationToken = default)
        => SendAsync(EngineAction.Apply, moduleIds, confirmedRiskIds, restorePointPolicy, targetUserSid,
            operationOptions, cancellationToken);

    public Task<EngineOperationOutcome> RollbackAsync(
        IReadOnlyList<string> moduleIds,
        RestorePointPolicy restorePointPolicy,
        string? targetUserSid,
        CancellationToken cancellationToken = default)
        => SendAsync(EngineAction.Rollback, moduleIds, [], restorePointPolicy, targetUserSid, null, cancellationToken);

    /// <summary>
    /// Rolls back specific journal transactions by their immutable ids. The history page uses this
    /// so it never depends on "the most recent apply for this module".
    /// </summary>
    public Task<EngineOperationOutcome> RollbackTransactionsAsync(
        IReadOnlyList<string> journalEntryIds,
        string? targetUserSid,
        CancellationToken cancellationToken = default)
        => SendAsync(EngineAction.Rollback, [], [], RestorePointPolicy.Skip, targetUserSid, null, cancellationToken,
            journalEntryIds);

    public Task<EngineOperationOutcome> CreateRestorePointAsync(CancellationToken cancellationToken = default)
        => SendAsync(EngineAction.CreateRestorePoint, [], [], RestorePointPolicy.Skip, null, null, cancellationToken);

    /// <summary>
    /// Read-only round trip through the elevated host. Used by <c>--engine-check</c> to prove the
    /// real runas → pipe → nonce → host path works; it never modifies the system.
    /// </summary>
    public Task<EngineOperationOutcome> GetCatalogAsync(CancellationToken cancellationToken = default)
        => SendAsync(EngineAction.GetCatalog, [], [], RestorePointPolicy.Skip, null, null, cancellationToken);

    /// <summary>Builds the host command line. Kept separate so tests can assert the exact contract.</summary>
    internal static IReadOnlyList<string> BuildHostArguments(string pipeName, string nonce, int parentProcessId, string contentRoot)
    {
        return
        [
            "--pipe", pipeName,
            "--nonce", nonce,
            "--parent-pid", parentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--content-root", contentRoot
        ];
    }

    internal static string CreateNonce()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private async Task<EngineOperationOutcome> SendAsync(
        EngineAction action,
        IReadOnlyList<string> moduleIds,
        IReadOnlyList<string> confirmedRiskIds,
        RestorePointPolicy restorePointPolicy,
        string? targetUserSid,
        IReadOnlyDictionary<string, JsonElement>? operationOptions,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? journalEntryIds = null)
    {
        if (!IsAvailable)
        {
            return Failure($"未找到执行服务：{HostExecutablePath}");
        }

        string pipeName = "BaiWindowsTools-" + Guid.NewGuid().ToString("N");
        string nonce = CreateNonce();
        List<EngineProgressEvent> events = [];

        try
        {
            // 管道方向：本进程（普通权限、中完整性）创建服务端，提权后的执行服务作为客户端连接。
            // 反过来不行——高完整性进程创建的管道会挡住中完整性的界面进程。
            await using NamedPipeServerStream server = new(
                pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            Task<int> hostTask = _hostRunner(HostExecutablePath, BuildHostArguments(
                pipeName, nonce, Environment.ProcessId, _root.RootPath));

            using CancellationTokenSource waitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitTimeout.CancelAfter(TimeSpan.FromSeconds(60));

            // 执行服务可能因参数错误或 UAC 被拒而提前退出；此时必须立刻失败，
            // 而不是让用户对着进度条等满超时。
            Task connection = server.WaitForConnectionAsync(waitTimeout.Token);
            Task<int> earlyExit = hostTask.WaitAsync(waitTimeout.Token);
            Task finished = await Task.WhenAny(connection, earlyExit).ConfigureAwait(false);
            if (ReferenceEquals(finished, earlyExit) && earlyExit.IsCompletedSuccessfully)
            {
                return Failure($"执行服务在建立连接前退出（退出码 {earlyExit.Result}）。可能是参数错误、管理员授权被拒绝，或管道建立失败。");
            }

            await connection.ConfigureAwait(false);

            using StreamWriter writer = new(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using StreamReader reader = new(server, Encoding.UTF8, leaveOpen: true);

            EngineRequest request = new()
            {
                RequestId = Guid.NewGuid().ToString("D"),
                Action = action,
                SessionNonce = nonce,
                ModuleIds = [.. moduleIds],
                ConfirmedRiskIds = [.. confirmedRiskIds],
                RestorePointPolicy = restorePointPolicy,
                TargetUserSid = targetUserSid ?? string.Empty,
                JournalEntryIds = journalEntryIds is null ? [] : [.. journalEntryIds],
                Options = operationOptions is null
                    ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    : new Dictionary<string, JsonElement>(operationOptions, StringComparer.Ordinal),
            };

            await writer.WriteLineAsync(JsonSerializer.Serialize(request, ContractJson.Options)).ConfigureAwait(false);

            EngineOperationOutcome? outcome = null;
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                EngineEvent engineEvent;
                try
                {
                    engineEvent = JsonSerializer.Deserialize<EngineEvent>(line, ContractJson.Options)!;
                }
                catch (JsonException)
                {
                    continue;
                }

                switch (engineEvent.EventType)
                {
                    case EngineEventType.RequestCompleted:
                        outcome = Success(engineEvent.Result, events);
                        break;
                    case EngineEventType.RequestFailed:
                        outcome = Failure(
                            message: engineEvent.Message ?? string.Empty,
                            data: engineEvent.Result?.Data,
                            events: events,
                            code: engineEvent.Result?.ErrorCode.ToString() ?? "OperationFailed");
                        break;
                    default:
                        events.Add(new EngineProgressEvent(
                            engineEvent.EventType,
                            engineEvent.Level ?? EngineLogLevel.Information,
                            engineEvent.Message ?? string.Empty,
                            null));
                        break;
                }

                if (outcome is not null)
                {
                    break;
                }
            }

            if (outcome is null)
            {
                int exitCode = await SafeWaitAsync(hostTask).ConfigureAwait(false);
                return Failure($"执行服务未返回结果（进程退出码 {exitCode}）。", null, events);
            }

            return outcome;
        }
        catch (OperationCanceledException)
        {
            return Failure("执行请求已取消或超时。", null, events);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or JsonException or InvalidOperationException)
        {
            return Failure("执行请求失败：" + exception.Message, null, events);
        }
    }

    private static async Task<int> SafeWaitAsync(Task<int> hostTask)
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            return await hostTask.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            return -1;
        }
    }

    private static EngineOperationOutcome Success(EngineRequestResult? result, IReadOnlyList<EngineProgressEvent> events)
        => new(true, result?.Status ?? ExecutionStatus.Succeeded, result?.Data, null, null, events);

    private static EngineOperationOutcome Failure(
        string message,
        JsonElement? data = null,
        IReadOnlyList<EngineProgressEvent>? events = null,
        string code = "OperationFailed")
        => new(false, ExecutionStatus.Failed, data, code, message, events ?? []);

    /// <summary>Starts the host elevated; the UAC prompt appears here by design.</summary>
    private static async Task<int> RunHostAsync(string executablePath, IReadOnlyList<string> arguments)
    {
        System.Diagnostics.ProcessStartInfo startInfo = new()
        {
            FileName = executablePath,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            // 提权启动必须走 shell（UseShellExecute = true），而该模式下 .NET 不会使用
            // ArgumentList，必须自己拼好带引号的命令行；否则执行主机收不到任何参数会立即退出。
            Arguments = BuildCommandLine(arguments),
        };

        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动执行服务。");
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }

    /// <summary>Quotes arguments for a shell-executed command line (Windows rules).</summary>
    internal static string BuildCommandLine(IReadOnlyList<string> arguments)
    {
        StringBuilder builder = new();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(QuoteArgument(argument));
        }

        return builder.ToString();
    }

    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(static c => c is ' ' or '\t' or '"'))
        {
            return argument;
        }

        StringBuilder quoted = new("\"");
        int backslashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                quoted.Append('\\', (backslashes * 2) + 1);
                quoted.Append('"');
                backslashes = 0;
                continue;
            }

            quoted.Append('\\', backslashes);
            backslashes = 0;
            quoted.Append(character);
        }

        quoted.Append('\\', backslashes * 2);
        quoted.Append('"');
        return quoted.ToString();
    }
}
