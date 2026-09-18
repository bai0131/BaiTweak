using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.App.Tests;

/// <summary>
/// Verifies the elevated-host client contract against an in-process fake host.
/// These tests never launch a real elevated process and never modify the system: the fake host
/// speaks the same JSON Lines protocol over a named pipe.
/// </summary>
public sealed class EngineHostClientTests
{
    /// <summary>Fake host: connects to the pipe the client created, reads one request, writes the given events.</summary>
    private static Func<string, IReadOnlyList<string>, Task<int>> FakeHost(
        Func<EngineRequest, IEnumerable<EngineEvent>> respond,
        Action<EngineRequest>? inspect = null)
    {
        return async (_, arguments) =>
        {
            string pipeName = arguments[arguments.ToList().IndexOf("--pipe") + 1];
            string nonce = arguments[arguments.ToList().IndexOf("--nonce") + 1];

            // 界面的 EngineHostClient 创建管道服务端；假执行服务必须扮演客户端去连接。
            await using NamedPipeClientStream client = new(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            await client.ConnectAsync(timeout.Token);

            using StreamReader reader = new(client, Encoding.UTF8, leaveOpen: true);
            await using StreamWriter writer = new(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            string line = await reader.ReadLineAsync(timeout.Token) ?? throw new InvalidOperationException("no request");
            EngineRequest request = JsonSerializer.Deserialize<EngineRequest>(line, ContractJson.Options)!;
            inspect?.Invoke(request);
            Assert.Equal(nonce, request.SessionNonce);

            foreach (EngineEvent engineEvent in respond(request))
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(engineEvent, ContractJson.Options));
            }

            return 0;
        };
    }

    private static EngineEvent Event(EngineEventType type, string requestId, string message,
        ExecutionStatus status = ExecutionStatus.Succeeded, JsonElement? data = null, EngineErrorCode? errorCode = null)
        => new()
        {
            RequestId = requestId,
            EventType = type,
            TimestampUtc = DateTimeOffset.UtcNow,
            Level = type == EngineEventType.RequestFailed ? EngineLogLevel.Error : EngineLogLevel.Information,
            Message = message,
            Result = type is EngineEventType.RequestCompleted or EngineEventType.RequestFailed
                ? new EngineRequestResult
                {
                    RequestId = requestId,
                    Action = EngineAction.Apply,
                    Status = status,
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    Data = data,
                    ErrorCode = errorCode ?? EngineErrorCode.None
                }
                : null
        };

    private static TempContentRoot CreateHostRoot()
    {
        TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        Directory.CreateDirectory(Path.Combine(root.RootPath, "engine"));
        File.WriteAllText(Path.Combine(root.RootPath, "engine", "BaiWindowsTools.EngineHost.exe"), "stub");
        return root;
    }

    [Fact]
    public void Host_availability_reflects_executable_presence()
    {
        using TempContentRoot root = CreateHostRoot();
        using TempContentRoot withoutHost = TempContentRoot.CreateWithRealCatalog();

        Assert.True(new EngineHostClient(ContentRootLocator.Resolve(root.RootPath)).IsAvailable);
        Assert.False(new EngineHostClient(ContentRootLocator.Resolve(withoutHost.RootPath)).IsAvailable);
    }

    [Fact]
    public void Host_is_also_found_in_the_development_publish_layout()
    {
        // 源码树里执行服务位于 publish\engine\，安装版位于 engine\；两者都必须位于内容根之内。
        using TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        string devPath = Path.Combine(root.RootPath, "publish", "engine", "BaiWindowsTools.EngineHost.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(devPath)!);
        File.WriteAllText(devPath, "stub");

        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath));

        Assert.True(client.IsAvailable);
        Assert.Equal(devPath, client.HostExecutablePath, ignoreCase: true);
        Assert.StartsWith(root.RootPath, client.HostExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Host_arguments_follow_the_agreed_contract()
    {
        IReadOnlyList<string> arguments = EngineHostClient.BuildHostArguments(
            "BaiWindowsTools-test1234", "nonce-value", 4321, @"C:\Program Files\BaiWindowsTools");

        Assert.Equal(
            ["--pipe", "BaiWindowsTools-test1234", "--nonce", "nonce-value", "--parent-pid", "4321",
             "--content-root", @"C:\Program Files\BaiWindowsTools"],
            arguments);
    }

    [Fact]
    public void Command_line_joins_arguments_with_spaces()
    {
        // 提权启动必须用命令行字符串（UseShellExecute 模式下 .NET 不使用 ArgumentList），
        // 因此拼接规则必须正确，否则执行主机会收不到参数。
        Assert.Equal(
            "--pipe BaiWindowsTools-abc --nonce xyz --parent-pid 42",
            EngineHostClient.BuildCommandLine(["--pipe", "BaiWindowsTools-abc", "--nonce", "xyz", "--parent-pid", "42"]));
    }

    [Theory]
    // 不含空格/引号的参数不需要加引号（此时结尾反斜杠也不必加倍）
    [InlineData("C:\\Trailing\\", "C:\\Trailing\\")]
    // 含空格的安装路径需要加引号
    [InlineData("C:\\Program Files\\BaiWindowsTools", "\"C:\\Program Files\\BaiWindowsTools\"")]
    // 加引号时结尾反斜杠必须加倍，否则会转义掉收尾引号
    [InlineData("C:\\Program Files\\", "\"C:\\Program Files\\\\\"")]
    // 内嵌引号：前面的反斜杠加倍，引号本身转义
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    public void Command_line_quotes_only_what_needs_quoting(string argument, string expected)
    {
        Assert.Equal(expected, EngineHostClient.BuildCommandLine([argument]));
    }

    [Fact]
    public void Nonce_is_high_entropy_and_url_safe()
    {
        string first = EngineHostClient.CreateNonce();
        string second = EngineHostClient.CreateNonce();

        Assert.NotEqual(first, second);
        Assert.True(first.Length >= 43, "nonce 长度需满足执行服务的最小熵要求");
        Assert.DoesNotContain('+', first);
        Assert.DoesNotContain('/', first);
        Assert.DoesNotContain('=', first);
    }

    [Fact]
    public async Task Apply_sends_confirmed_risk_ids_and_returns_progress_events()
    {
        using TempContentRoot root = CreateHostRoot();
        EngineRequest? captured = null;
        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath), FakeHost(request =>
        {
            string id = request.RequestId;
            return
            [
                Event(EngineEventType.RequestAccepted, id, "accepted"),
                Event(EngineEventType.RestorePointCompleted, id, "还原点已创建"),
                Event(EngineEventType.ModuleStarted, id, "开始处理 SVC-02"),
                Event(EngineEventType.ModuleCompleted, id, "SVC-02 完成"),
                Event(EngineEventType.RequestCompleted, id, "done", data: JsonDocument.Parse("""{"ok":true}""").RootElement.Clone())
            ];
        }, request => captured = request));

        EngineOperationOutcome outcome = await client.ApplyAsync(
            ["SVC-02"], ["SVC-02"], RestorePointPolicy.Required, targetUserSid: null);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal(4, outcome.Events.Count);
        Assert.Contains(outcome.Events, e => e.EventType == EngineEventType.RestorePointCompleted);
        Assert.Contains(outcome.Events, e => e.EventType == EngineEventType.ModuleStarted);
        Assert.NotNull(captured);
        Assert.Equal(EngineAction.Apply, captured!.Action);
        Assert.Equal(["SVC-02"], captured.ModuleIds);
        Assert.Equal(["SVC-02"], captured.ConfirmedRiskIds);
        Assert.Equal(RestorePointPolicy.Required, captured.RestorePointPolicy);
        Assert.Equal(ProtocolConstants.CurrentVersion, captured.ProtocolVersion);
    }

    [Fact]
    public async Task Host_refusal_is_reported_as_failure_with_error_code()
    {
        using TempContentRoot root = CreateHostRoot();
        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath), FakeHost(request =>
        [
            Event(EngineEventType.RequestAccepted, request.RequestId, "accepted"),
            Event(EngineEventType.RequestFailed, request.RequestId,
                "InvalidRequest: module 'NET-02' is locked because it cannot be fully reverted.",
                ExecutionStatus.Failed, errorCode: EngineErrorCode.InvalidRequest)
        ]));

        EngineOperationOutcome outcome = await client.ApplyAsync(["NET-02"], [], RestorePointPolicy.Skip, null);

        Assert.False(outcome.Ok);
        Assert.Equal("InvalidRequest", outcome.ErrorCode);
        Assert.Contains("locked", outcome.Message);
        Assert.Equal(ExecutionStatus.Failed, outcome.Status);
    }

    [Fact]
    public async Task Rollback_sends_no_risk_confirmations()
    {
        using TempContentRoot root = CreateHostRoot();
        EngineRequest? captured = null;
        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath), FakeHost(request =>
        [
            Event(EngineEventType.RequestCompleted, request.RequestId, "done")
        ], request => captured = request));

        EngineOperationOutcome outcome = await client.RollbackAsync(["REG-13"], RestorePointPolicy.AttemptAndContinueOnFailure, null);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.NotNull(captured);
        Assert.Equal(EngineAction.Rollback, captured!.Action);
        Assert.Empty(captured.ConfirmedRiskIds);
        Assert.Equal(RestorePointPolicy.AttemptAndContinueOnFailure, captured.RestorePointPolicy);
    }

    [Fact]
    public async Task Transaction_rollback_sends_ids_as_journal_entries_not_modules()
    {
        // 这是历史页批量回滚依赖的契约：事务 ID 必须进入 JournalEntryIds。
        // 一旦被当作 ModuleIds 发送，执行入口会去目录里找“名为 GUID 的模块”并失败。
        using TempContentRoot root = CreateHostRoot();
        EngineRequest? captured = null;
        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath), FakeHost(request =>
        [
            Event(EngineEventType.RequestCompleted, request.RequestId, "done")
        ], request => captured = request));

        string[] ids =
        [
            "6502581f-6db0-495f-928b-d825b6434cd1",
            "1235ac1b-9498-47d7-9511-1676970d3661",
        ];
        EngineOperationOutcome outcome = await client.RollbackTransactionsAsync(ids, null);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.NotNull(captured);
        Assert.Empty(captured!.ModuleIds);
        Assert.Equal(ids, captured.JournalEntryIds);
        Assert.Equal(RestorePointPolicy.Skip, captured.RestorePointPolicy);
    }

    [Fact]
    public async Task Missing_host_is_reported_without_throwing()
    {
        using TempContentRoot root = TempContentRoot.CreateWithRealCatalog();
        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath));

        EngineOperationOutcome outcome = await client.ApplyAsync(["REG-13"], [], RestorePointPolicy.Skip, null);

        Assert.False(outcome.Ok);
        Assert.Contains("未找到执行服务", outcome.Message);
    }

    [Fact]
    public async Task Host_exit_without_result_is_reported_as_failure()
    {
        using TempContentRoot root = CreateHostRoot();
        EngineHostClient client = new(ContentRootLocator.Resolve(root.RootPath), FakeHost(_ => []));

        EngineOperationOutcome outcome = await client.ApplyAsync(["REG-13"], [], RestorePointPolicy.Skip, null);

        Assert.False(outcome.Ok);
        Assert.Contains("未返回结果", outcome.Message);
    }
}
