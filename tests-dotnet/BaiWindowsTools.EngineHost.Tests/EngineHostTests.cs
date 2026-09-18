using System.Text;
using System.Text.Json;
using BaiWindowsTools.Contracts;
using BaiWindowsTools.EngineHost;

namespace BaiWindowsTools.EngineHost.Tests;

public sealed class EngineHostTests : IDisposable
{
    private const string Nonce = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
    private readonly string _root;

    public EngineHostTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools.EngineHost.Tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "toolkit.ps1"), "# test-only fixture");
        File.WriteAllText(Path.Combine(_root, "engine-api.ps1"), "# test-only fixture");
        // Mutating requests must be rejected by host-side validation before this script is ever
        // started; the stub guarantees a test can never touch the real system even if it were.
        File.WriteAllText(Path.Combine(_root, "engine-exec.ps1"), "# test-only fixture: never executed in these tests");
        File.WriteAllText(Path.Combine(_root, "config", "modules.json"), """
            {
              "schemaVersion": 2,
              "catalogVersion": "test-1",
              "categories": [{ "id": "MNT", "name": "Maintenance" }],
              "modules": [
                {
                  "id": "MNT-READ", "name": "Read", "category": "MNT", "risk": "low",
                  "readOnly": true,
                  "ops": [{ "type": "command", "operationId": "MNT-READ.op01", "shell": "cmd", "apply": "ver", "rollback": "" }]
                },
                {
                  "id": "MNT-LOCKED", "name": "Locked", "category": "MNT", "risk": "high", "locked": true,
                  "ops": [{ "type": "locked", "operationId": "MNT-LOCKED.op01", "name": "irreversible" }]
                },
                {
                  "id": "MNT-RISKY", "name": "Risky", "category": "MNT", "risk": "high", "needConfirm": true,
                  "ops": [{ "type": "command", "operationId": "MNT-RISKY.op01", "shell": "cmd", "apply": "ver", "rollback": "ver" }]
                }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(_root, "config", "profiles.json"), """
            {
              "schemaVersion": 2,
              "catalogVersion": "test-1",
              "profiles": [{ "id": "safe", "name": "Safe", "modules": ["MNT-READ"] }]
            }
            """);
    }

    [Fact]
    public void Arguments_accept_valid_normal_and_stdio_modes()
    {
        Assert.True(HostArguments.TryParse(
            ["--pipe", "random-pipe-name-123456", "--nonce", Nonce, "--parent-pid", "42", "--content-root", _root],
            out HostArguments? normal, out _));
        Assert.False(normal!.StdioTest);
        Assert.Equal(42, normal.ParentProcessId);

        Assert.True(HostArguments.TryParse(
            ["--stdio-test", "--nonce", Nonce, "--content-root", _root], out HostArguments? stdio, out _));
        Assert.True(stdio!.StdioTest);
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--pipe")]
    public void Arguments_reject_unknown_or_malformed_values(string badArgument)
    {
        string[] args = badArgument == "--pipe"
            ? ["--pipe", "bad", "--nonce", Nonce, "--parent-pid", "1", "--content-root", "C:\\"]
            : [badArgument, "value", "--nonce", Nonce, "--content-root", "C:\\", "--stdio-test"];

        Assert.False(HostArguments.TryParse(args, out _, out string error));
        Assert.DoesNotContain(Nonce, error);
    }

    [Fact]
    public void Arguments_reject_short_nonce_and_nonpositive_parent()
    {
        Assert.False(HostArguments.TryParse(
            ["--pipe", "random-pipe-name-123456", "--nonce", "c2hvcnQ", "--parent-pid", "1", "--content-root", _root],
            out _, out _));
        Assert.False(HostArguments.TryParse(
            ["--pipe", "random-pipe-name-123456", "--nonce", Nonce, "--parent-pid", "0", "--content-root", _root],
            out _, out _));
    }

    [Fact]
    public void Content_root_requires_files_and_blocks_traversal()
    {
        Assert.True(ContentRoot.TryValidate(_root, out ContentRoot? contentRoot, out _));
        Assert.Equal(Path.Combine(_root, "toolkit.ps1"), contentRoot!.ToolkitPath);
        Assert.Throws<ArgumentException>(() => ContentRoot.ResolveContained(_root, Path.Combine("..", "outside.ps1")));

        File.Delete(Path.Combine(_root, "toolkit.ps1"));
        Assert.False(ContentRoot.TryValidate(_root, out _, out _));
    }

    [Fact]
    public async Task Oversized_request_line_is_refused()
    {
        await using MemoryStream input = new(Encoding.UTF8.GetBytes(new string('x', JsonLineProtocol.MaximumRequestBytes + 1)));
        await Assert.ThrowsAsync<RequestLineTooLargeException>(() =>
            JsonLineProtocol.ReadLineAsync(input, CancellationToken.None));
    }

    [Fact]
    public async Task Nonce_mismatch_fails_and_closes_session()
    {
        ContentRoot.TryValidate(_root, out ContentRoot? root, out _);
        EngineSession session = new(root!, DecodeNonce(Nonce));
        string request = RequestJson("getCatalog", "___________________________________________");

        (bool keepOpen, List<EngineEvent> events) = await InvokeAsync(session, request);

        Assert.False(keepOpen);
        EngineEvent failure = Assert.Single(events);
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Equal(EngineErrorCode.Unauthorized, failure.ErrorCode);
        Assert.DoesNotContain(Nonce, failure.Message);
    }

    [Fact]
    public async Task GetCatalog_combines_checked_catalog_files()
    {
        ContentRoot.TryValidate(_root, out ContentRoot? root, out _);
        EngineSession session = new(root!, DecodeNonce(Nonce));

        (bool keepOpen, List<EngineEvent> events) = await InvokeAsync(session, RequestJson("getCatalog", Nonce));

        Assert.True(keepOpen);
        Assert.Equal(EngineEventType.RequestAccepted, events[0].EventType);
        EngineEvent completed = events[^1];
        Assert.Equal(EngineEventType.RequestCompleted, completed.EventType);
        CatalogDocument catalog = completed.Result!.Data!.Value.Deserialize<CatalogDocument>(ContractJson.Options)!;
        Assert.Equal("test-1", catalog.CatalogVersion);
        Assert.Equal(3, catalog.Modules.Count);
        Assert.Contains(catalog.Modules, static module => module.Id == "MNT-READ" && module.ReadOnly);
        Assert.Contains(catalog.Modules, static module => module.Id == "MNT-LOCKED" && module.Locked);
        Assert.Contains(catalog.Modules, static module => module.Id == "MNT-RISKY" && module.NeedConfirm);
        Assert.Equal("safe", Assert.Single(catalog.Profiles).Id);
    }

    [Theory]
    [InlineData("apply", "MNT-NOPE", null, "unknown module")]
    [InlineData("apply", "MNT-LOCKED", null, "locked module")]
    [InlineData("apply", "MNT-RISKY", null, "high risk without confirmation")]
    [InlineData("rollback", "MNT-NOPE", null, "unknown module for rollback")]
    [InlineData("apply", null, null, "no module selected")]
    public async Task Mutating_requests_are_rejected_before_any_work_starts(string action, string? moduleId, string? confirm, string reason)
    {
        ContentRoot.TryValidate(_root, out ContentRoot? root, out _);
        EngineSession session = new(root!, DecodeNonce(Nonce));

        string modules = moduleId is null ? "[]" : $"[\"{moduleId}\"]";
        string confirmed = confirm is null ? "[]" : $"[\"{confirm}\"]";
        string request = $$"""
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"{{action}}","sessionNonce":"{{Nonce}}","moduleIds":{{modules}},"confirmedRiskIds":{{confirmed}}}
            """;

        (_, List<EngineEvent> events) = await InvokeAsync(session, request);

        Assert.Equal(EngineEventType.RequestAccepted, events[0].EventType);
        EngineEvent failure = events[^1];
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Equal(ExecutionStatus.Failed, failure.Result!.Status);
        Assert.Equal(EngineErrorCode.InvalidRequest, failure.ErrorCode);
        Assert.Contains("InvalidRequest", failure.Message);
        Assert.False(
            File.Exists(Path.Combine(_root, "engine-exec.ps1.log")),
            $"请求因“{reason}”被拒绝时不应启动执行脚本");
    }

    [Fact]
    public async Task Locked_module_cannot_be_rolled_back_either()
    {
        ContentRoot.TryValidate(_root, out ContentRoot? root, out _);
        EngineSession session = new(root!, DecodeNonce(Nonce));
        string request = """
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"rollback","sessionNonce":"NONCE","moduleIds":["MNT-LOCKED"]}
            """.Replace("NONCE", Nonce, StringComparison.Ordinal);

        (_, List<EngineEvent> events) = await InvokeAsync(session, request);

        EngineEvent failure = events[^1];
        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Contains("locked", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unknown_action_is_rejected_by_contract_deserializer()
    {
        ContentRoot.TryValidate(_root, out ContentRoot? root, out _);
        EngineSession session = new(root!, DecodeNonce(Nonce));

        (bool keepOpen, List<EngineEvent> events) = await InvokeAsync(session, RequestJson("formatDisk", Nonce));

        Assert.False(keepOpen);
        EngineEvent failure = Assert.Single(events);
        Assert.Equal(EngineErrorCode.InvalidRequest, failure.ErrorCode);
    }

    /// <summary>
    /// 列表参数必须**拼成一个逗号分隔的 token** 传给 engine-exec.ps1。
    /// 一个 id 一个参数是不行的：`powershell -File` 不解析表达式，绑定器只把第一个值给
    /// `[string[]]$ModuleIds`，其余当成位置参数落到后面的参数上——实测第二个模块 id 被绑成了
    /// 事务 ID，回滚请求报「账本中不存在事务: GAM-03」。界面此前从来没有一次提交多个模块，
    /// 这条路径一直没被执行到；预设「一键应用」与历史页批量回滚都会走它。
    /// 这里用替身脚本记录自己收到的参数，把编码钉住（不执行任何系统变更）。
    /// </summary>
    [Fact]
    public async Task Mutating_request_passes_id_lists_as_one_comma_joined_argument()
    {
        File.WriteAllText(Path.Combine(_root, "config", "modules.json"), """
            {
              "schemaVersion": 2,
              "catalogVersion": "test-1",
              "categories": [{ "id": "MNT", "name": "Maintenance" }],
              "modules": [
                { "id": "MNT-READ", "name": "Read", "category": "MNT", "risk": "low", "readOnly": true,
                  "ops": [{ "type": "command", "operationId": "MNT-READ.op01", "shell": "cmd", "apply": "ver", "rollback": "" }] },
                { "id": "MNT-A", "name": "A", "category": "MNT", "risk": "low",
                  "ops": [{ "type": "command", "operationId": "MNT-A.op01", "shell": "cmd", "apply": "ver", "rollback": "ver" }] },
                { "id": "MNT-B", "name": "B", "category": "MNT", "risk": "low",
                  "ops": [{ "type": "command", "operationId": "MNT-B.op01", "shell": "cmd", "apply": "ver", "rollback": "ver" }] }
              ]
            }
            """);

        string argFile = Path.Combine(_root, "engine-exec-args.txt");
        File.WriteAllText(Path.Combine(_root, "engine-exec.ps1"), $$"""
            $lines = @($args | ForEach-Object { [string]$_ })
            [IO.File]::WriteAllLines('{{argFile.Replace("\\", "\\\\")}}', $lines, [Text.UTF8Encoding]::new($false))
            $resultPath = ''
            for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -eq '-ResultPath') { $resultPath = $lines[$i + 1] } }
            [IO.File]::WriteAllText($resultPath, '{"ok":true,"action":"apply","modules":[],"errors":[]}', [Text.UTF8Encoding]::new($false))
            """);

        const string first = "11111111-1111-1111-1111-111111111111";
        const string second = "22222222-2222-2222-2222-222222222222";
        ContentRoot.TryValidate(_root, out ContentRoot? root, out _);
        EngineSession session = new(root!, DecodeNonce(Nonce));

        string apply = $$"""
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"apply","sessionNonce":"{{Nonce}}","moduleIds":["MNT-A","MNT-B"]}
            """;
        (_, List<EngineEvent> events) = await InvokeAsync(session, apply);

        Assert.Equal(EngineEventType.RequestCompleted, events[^1].EventType);
        Assert.True(File.Exists(argFile), $"替身脚本没有被启动：{events[^1].Message}");
        string[] recorded = File.ReadAllLines(argFile);
        int moduleIndex = Array.IndexOf(recorded, "-ModuleIds");
        Assert.True(moduleIndex >= 0, "宿主必须传 -ModuleIds");
        Assert.Equal("MNT-A,MNT-B", recorded[moduleIndex + 1]);

        string rollback = $$"""
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add160","action":"rollback","sessionNonce":"{{Nonce}}","journalEntryIds":["{{first}}","{{second}}"]}
            """;
        (_, List<EngineEvent> rollbackEvents) = await InvokeAsync(session, rollback);

        Assert.Equal(EngineEventType.RequestCompleted, rollbackEvents[^1].EventType);
        string[] rollbackRecorded = File.ReadAllLines(argFile);
        int entryIndex = Array.IndexOf(rollbackRecorded, "-JournalEntryIds");
        Assert.True(entryIndex >= 0, "宿主必须传 -JournalEntryIds");
        Assert.Equal($"{first},{second}", rollbackRecorded[entryIndex + 1]);
    }

    [Fact]
    public async Task Cancelled_read_is_observed()
    {
        await using BlockingReadStream stream = new();
        using CancellationTokenSource cancellation = new();
        Task<string?> read = JsonLineProtocol.ReadLineAsync(stream, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string RequestJson(string action, string nonce) => $$"""
        {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"{{action}}","sessionNonce":"{{nonce}}"}
        """;

    private static async Task<(bool KeepOpen, List<EngineEvent> Events)> InvokeAsync(EngineSession session, string request)
    {
        await using MemoryStream output = new();
        bool keepOpen = await session.HandleLineAsync(request, output, CancellationToken.None);
        string text = Encoding.UTF8.GetString(output.ToArray());
        List<EngineEvent> events = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<EngineEvent>(line, ContractJson.Options)!)
            .ToList();
        return (keepOpen, events);
    }

    private static byte[] DecodeNonce(string nonce)
    {
        string base64 = nonce.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        return Convert.FromBase64String(base64);
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
