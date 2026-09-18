using System.Text;
using System.Text.Json;
using BaiWindowsTools.Contracts;
using BaiWindowsTools.EngineHost;

namespace BaiWindowsTools.EngineHost.Tests;

/// <summary>
/// 写操作失败原因必须原样到达调用方。
///
/// 这些用例用一个桩工作进程（只把预置的 JSON 拷到 -ResultPath，不触碰任何系统状态）驱动真实的
/// 会话路径，覆盖三类结果形状：请求级 error、模块级 errors[]、以及只有每操作 detail 的情况。
/// 起因是实测发现模块级失败（例如“该模块已有未回滚记录”）的原因不在顶层 error 字段里，
/// 界面因此只能显示一句没有信息量的 “execution failed”。
/// </summary>
public sealed class MutatingFailureMessageTests : IDisposable
{
    private const string Nonce = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
    private const string Reason = "该模块已有未回滚记录；请先 Rollback，防止覆盖原始快照";

    private readonly string _root;
    private readonly string _payloadPath;

    public MutatingFailureMessageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools.HostMsg.Tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "toolkit.ps1"), "# test-only fixture");
        File.WriteAllText(Path.Combine(_root, "engine-api.ps1"), "# test-only fixture");
        _payloadPath = Path.Combine(_root, "stub-payload.json");
        File.WriteAllText(Path.Combine(_root, "config", "modules.json"), """
            {
              "schemaVersion": 2,
              "catalogVersion": "test-1",
              "categories": [{ "id": "MNT", "name": "Maintenance" }],
              "modules": [
                {
                  "id": "MNT-PLAIN", "name": "Plain", "category": "MNT", "risk": "low",
                  "ops": [{ "type": "command", "operationId": "MNT-PLAIN.op01", "shell": "cmd", "apply": "ver", "rollback": "ver" }]
                }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(_root, "config", "profiles.json"), """
            {
              "schemaVersion": 2,
              "catalogVersion": "test-1",
              "profiles": [{ "id": "safe", "name": "Safe", "modules": ["MNT-PLAIN"] }]
            }
            """);

        // 桩脚本保持纯 ASCII，因此不受无 BOM 脚本被按 ANSI 解码的影响；中文只出现在它原样
        // 拷贝的 payload 文件里，这样测的是真实的编码路径。
        File.WriteAllText(Path.Combine(_root, "engine-exec.ps1"), """
            param(
                [string]$Action,
                [string[]]$ModuleIds,
                [string[]]$JournalEntryIds,
                [string[]]$ConfirmedRiskIds,
                [string]$RestorePointPolicy,
                [string]$RequestId,
                [string]$TargetUserSid,
                [string]$OptionsPath,
                [string]$EventPath,
                [string]$ResultPath
            )
            [IO.File]::Copy((Join-Path $PSScriptRoot 'stub-payload.json'), $ResultPath, $true)
            if ($EventPath) { [IO.File]::WriteAllText($EventPath, '') }
            exit 0
            """);
    }

    [Fact]
    public async Task Module_level_failure_reason_reaches_the_caller()
    {
        WritePayload($$"""
        {
          "ok": false,
          "action": "apply",
          "modules": [
            {
              "moduleId": "MNT-PLAIN", "status": "Failed", "changed": false, "transactionId": "",
              "operations": [
                { "operationId": "MNT-PLAIN.op01", "type": "guard", "target": "MNT-PLAIN", "ok": false, "skipped": false, "detail": "{{Reason}}" }
              ]
            }
          ],
          "errors": ["MNT-PLAIN: {{Reason}}"]
        }
        """);

        EngineEvent failure = await InvokeApplyAsync();

        Assert.Equal(EngineEventType.RequestFailed, failure.EventType);
        Assert.Contains(Reason, failure.Message);
        Assert.DoesNotContain("execution failed", failure.Message);
    }

    [Fact]
    public async Task Failure_detail_falls_back_to_the_first_failed_operation()
    {
        // 守卫类结果只写每操作 detail，errors[] 为空；这条路径必须也能拿到原因。
        WritePayload($$"""
        {
          "ok": false,
          "action": "apply",
          "modules": [
            {
              "moduleId": "MNT-PLAIN", "status": "Failed", "changed": false, "transactionId": "",
              "operations": [
                { "operationId": "MNT-PLAIN.op01", "type": "guard", "target": "MNT-PLAIN", "ok": false, "skipped": false, "detail": "{{Reason}}" }
              ]
            }
          ],
          "errors": []
        }
        """);

        EngineEvent failure = await InvokeApplyAsync();

        Assert.Contains(Reason, failure.Message);
    }

    [Fact]
    public async Task Skipped_operations_are_not_reported_as_the_failure_reason()
    {
        // 只有“失败”的操作才能当失败原因；全部操作被跳过时不能被当成错误信息。
        WritePayload("""
        {
          "ok": false,
          "action": "apply",
          "modules": [
            {
              "moduleId": "MNT-PLAIN", "status": "Failed", "changed": false, "transactionId": "",
              "operations": [
                { "operationId": "MNT-PLAIN.op01", "type": "task", "target": "x", "ok": true, "skipped": true, "detail": "无可禁用任务(或不存在)，跳过" }
              ]
            }
          ],
          "errors": []
        }
        """);

        EngineEvent failure = await InvokeApplyAsync();

        Assert.DoesNotContain("跳过", failure.Message);
    }

    [Fact]
    public async Task Request_level_error_is_preferred_when_present()
    {
        WritePayload($$"""
        { "ok": false, "errorCode": "TransactionNotRollbackable", "error": "事务 abc 当前状态 Reverted 不允许回滚", "action": "apply" }
        """);

        EngineEvent failure = await InvokeApplyAsync();

        Assert.Contains("不允许回滚", failure.Message);
        Assert.Equal(EngineErrorCode.InvalidRequest, failure.ErrorCode);
    }

    private void WritePayload(string json)
        => File.WriteAllText(_payloadPath, json, new UTF8Encoding(false));

    private async Task<EngineEvent> InvokeApplyAsync()
    {
        Assert.True(ContentRoot.TryValidate(_root, out ContentRoot? root, out string error), error);
        EngineSession session = new(root!, DecodeNonce(Nonce));
        string request = """
            {"protocolVersion":1,"requestId":"e1b204d1-30cc-4c95-b120-67ca06add159","action":"apply","sessionNonce":"NONCE","moduleIds":["MNT-PLAIN"],"confirmedRiskIds":[]}
            """.Replace("NONCE", Nonce, StringComparison.Ordinal);

        await using MemoryStream output = new();
        await session.HandleLineAsync(request, output, CancellationToken.None);
        List<EngineEvent> events = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<EngineEvent>(line, ContractJson.Options)!)
            .ToList();
        return events[^1];
    }

    private static byte[] DecodeNonce(string nonce)
    {
        string base64 = nonce.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        return Convert.FromBase64String(base64);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
