using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BaiWindowsTools.Contracts;

namespace BaiWindowsTools.EngineHost;

public sealed class EngineSession(ContentRoot contentRoot, byte[] expectedNonce)
{
    private static readonly HashSet<EngineAction> AllowedActions =
    [
        EngineAction.GetCatalog,
        EngineAction.GetStatus,
        EngineAction.Preflight,
        EngineAction.Apply,
        EngineAction.Rollback,
        EngineAction.CreateRestorePoint,
        EngineAction.ListDnsAdapters,
        EngineAction.ListAppxCandidates,
        EngineAction.Cancel
    ];

    private readonly ContentRoot _contentRoot = contentRoot;
    private readonly byte[] _expectedNonce = expectedNonce.ToArray();

    /// <summary>
    /// 强制结束写操作工作进程时可能留下的后果。工作进程逐操作落盘，因此它已经写进账本的
    /// 操作代表真实发生过的修改；这些记录可以按事务回滚，但用户必须知道自己报了超时/取消
    /// 的同时系统可能已经被改动，否则会以为“什么都没发生”。
    /// </summary>
    private const string InterruptedLedgerNotice =
        "工作进程被强制结束；它已写入账本的操作代表真实发生过的修改，可在「历史与回滚」页按事务回滚。";

    private static bool IsMutatingAction(EngineAction action)
        => action is EngineAction.Apply or EngineAction.Rollback or EngineAction.CreateRestorePoint;

    public async Task<bool> HandleLineAsync(string jsonLine, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jsonLine);
        ArgumentNullException.ThrowIfNull(output);

        string requestId = Guid.Empty.ToString("D");
        NonceVerification nonceVerification = VerifyNonceAndEnvelope(jsonLine);
        if (nonceVerification != NonceVerification.Match)
        {
            EngineErrorCode errorCode = nonceVerification == NonceVerification.Mismatch
                ? EngineErrorCode.Unauthorized
                : EngineErrorCode.InvalidRequest;
            string message = nonceVerification == NonceVerification.Mismatch
                ? "Unauthorized: session nonce did not match."
                : "InvalidRequest: malformed request envelope.";
            await WriteFailureAsync(output, requestId, null, errorCode, message,
                DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return false;
        }

        EngineRequest request;
        try
        {
            request = JsonSerializer.Deserialize<EngineRequest>(jsonLine, ContractJson.Options)
                ?? throw new JsonException("Request was null.");
            request = request with
            {
                ModuleIds = request.ModuleIds ?? [],
                JournalEntryIds = request.JournalEntryIds ?? [],
                Options = request.Options ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal),
                ConfirmedRiskIds = request.ConfirmedRiskIds ?? []
            };
            requestId = request.RequestId;
        }
        catch (JsonException)
        {
            await WriteFailureAsync(output, requestId, null, EngineErrorCode.InvalidRequest,
                "InvalidRequest: request JSON does not match the protocol contract.", DateTimeOffset.UtcNow,
                cancellationToken).ConfigureAwait(false);
            return false;
        }

        RequestValidationResult validation = EngineRequestValidator.Validate(request);
        if (!validation.IsValid)
        {
            EngineErrorCode code = validation.Errors.Any(error =>
                    error.Code == RequestValidationError.UnsupportedProtocolVersion)
                ? EngineErrorCode.UnsupportedProtocolVersion
                : EngineErrorCode.InvalidRequest;
            await WriteFailureAsync(output, requestId, request.Action, code,
                $"InvalidRequest: {string.Join(" ", validation.Errors.Select(error => error.Message))}",
                DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (!AllowedActions.Contains(request.Action))
        {
            await WriteFailureAsync(output, requestId, request.Action, EngineErrorCode.InvalidRequest,
                "InvalidRequest: action is not allowed.", DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            return false;
        }

        DateTimeOffset started = DateTimeOffset.UtcNow;
        await WriteEventAsync(output, new EngineEvent
        {
            RequestId = requestId,
            EventType = EngineEventType.RequestAccepted,
            TimestampUtc = started,
            Message = "Request accepted."
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            switch (request.Action)
            {
                case EngineAction.GetCatalog:
                    CatalogDocument catalog = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
                    await WriteCompletedAsync(output, request, started,
                        JsonSerializer.SerializeToElement(catalog, ContractJson.Options), cancellationToken).ConfigureAwait(false);
                    break;

                case EngineAction.Preflight:
                    JsonElement report = await RunPreflightAsync(output, requestId, cancellationToken).ConfigureAwait(false);
                    await WriteCompletedAsync(output, request, started, report, cancellationToken).ConfigureAwait(false);
                    break;

                case EngineAction.Apply:
                case EngineAction.Rollback:
                case EngineAction.CreateRestorePoint:
                {
                    MutatingOutcome outcome = await RunMutatingRequestAsync(output, request, started, cancellationToken)
                        .ConfigureAwait(false);
                    if (outcome.Ok)
                    {
                        await WriteCompletedAsync(output, request, started, outcome.Data, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteFailureAsync(output, requestId, request.Action, outcome.ErrorCode,
                            outcome.Message, started, CancellationToken.None).ConfigureAwait(false);
                    }

                    break;
                }

                case EngineAction.GetStatus:
                case EngineAction.ListDnsAdapters:
                case EngineAction.ListAppxCandidates:
                {
                    string apiAction = request.Action switch
                    {
                        EngineAction.GetStatus => "GetStatus",
                        EngineAction.ListDnsAdapters => "ListDnsAdapters",
                        _ => "ListAppxCandidates"
                    };
                    JsonElement payload = await RunReadOnlyApiAsync(output, requestId, apiAction, cancellationToken).ConfigureAwait(false);
                    await WriteCompletedAsync(output, request, started, payload, cancellationToken).ConfigureAwait(false);
                    break;
                }

                case EngineAction.Cancel:
                    await WriteFailureAsync(output, requestId, request.Action, EngineErrorCode.OperationFailed,
                        "NotImplemented: cancellation is handled by closing the session, not by this action.",
                        started, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    await WriteFailureAsync(output, requestId, request.Action, EngineErrorCode.InvalidRequest,
                        "InvalidRequest: action is not allowed.", started, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            string cancelMessage = "Cancelled: host or parent cancellation was requested.";
            if (IsMutatingAction(request.Action))
            {
                cancelMessage = cancelMessage + " " + InterruptedLedgerNotice;
            }

            await WriteFailureWithoutCancellationAsync(output, requestId, request.Action, EngineErrorCode.Cancelled,
                cancelMessage, started).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await WriteFailureAsync(output, requestId, request.Action, EngineErrorCode.TimedOut,
                "TimedOut: the read-only worker exceeded its time limit.", started, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (CatalogException exception)
        {
            await WriteFailureAsync(output, requestId, request.Action, EngineErrorCode.CatalogInvalid,
                $"CatalogInvalid: {exception.Message}", started, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await WriteFailureAsync(output, requestId, request.Action, EngineErrorCode.InternalError,
                "InternalError: the request could not be completed.", started, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return true;
    }

    private NonceVerification VerifyNonceAndEnvelope(string jsonLine)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(jsonLine, new JsonDocumentOptions
            {
                MaxDepth = ProtocolConstants.MaximumJsonDepth
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return NonceVerification.InvalidEnvelope;
            }

            string? nonce = null;
            int matches = 0;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("sessionNonce", StringComparison.OrdinalIgnoreCase))
                {
                    matches++;
                    nonce = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                }
            }

            if (matches != 1 || nonce is null)
            {
                return NonceVerification.InvalidEnvelope;
            }

            return SessionSecurity.FixedTimeNonceEquals(nonce, _expectedNonce)
                ? NonceVerification.Match
                : NonceVerification.Mismatch;
        }
        catch (JsonException)
        {
            return NonceVerification.InvalidEnvelope;
        }
    }

    private async Task<CatalogDocument> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        try
        {
            string modulesJson = await File.ReadAllTextAsync(_contentRoot.ModulesPath, cancellationToken).ConfigureAwait(false);
            string profilesJson = await File.ReadAllTextAsync(_contentRoot.ProfilesPath, cancellationToken).ConfigureAwait(false);

            JsonObject modulesNode = JsonNode.Parse(modulesJson, documentOptions: new JsonDocumentOptions
            {
                MaxDepth = ProtocolConstants.MaximumJsonDepth
            })?.AsObject() ?? throw new CatalogException("Module catalog root must be an object.");

            ModuleCatalogDocument modules = modulesNode.Deserialize<ModuleCatalogDocument>(ContractJson.Options)
                ?? throw new CatalogException("Module catalog was empty.");
            ProfileCatalogDocument profiles = JsonSerializer.Deserialize<ProfileCatalogDocument>(profilesJson, ContractJson.Options)
                ?? throw new CatalogException("Profile catalog was empty.");

            ValidateCatalog(modules, profiles);
            return new CatalogDocument
            {
                SchemaVersion = modules.SchemaVersion,
                CatalogVersion = modules.CatalogVersion,
                Categories = modules.Categories,
                Modules = modules.Modules,
                Profiles = profiles.Profiles
            };
        }
        catch (CatalogException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new CatalogException("Catalog files could not be safely parsed.", exception);
        }
    }

    private static void ValidateCatalog(ModuleCatalogDocument modules, ProfileCatalogDocument profiles)
    {
        if (modules.SchemaVersion <= 0 || profiles.SchemaVersion != modules.SchemaVersion ||
            !string.Equals(modules.CatalogVersion, profiles.CatalogVersion, StringComparison.Ordinal))
        {
            throw new CatalogException("Module and profile catalog versions do not match.");
        }

        HashSet<string> categories = new(StringComparer.Ordinal);
        if (modules.Categories.Any(category => string.IsNullOrWhiteSpace(category.Id) || !categories.Add(category.Id)))
        {
            throw new CatalogException("Category IDs must be non-empty and unique.");
        }

        HashSet<string> moduleIds = new(StringComparer.Ordinal);
        foreach (CatalogModule module in modules.Modules)
        {
            if (string.IsNullOrWhiteSpace(module.Id) || !moduleIds.Add(module.Id) || !categories.Contains(module.CategoryId))
            {
                throw new CatalogException("Module IDs and category references are invalid.");
            }

            HashSet<string> operationIds = new(StringComparer.Ordinal);
            if (module.Operations.Any(operation => string.IsNullOrWhiteSpace(operation.OperationId) ||
                                                   !operationIds.Add(operation.OperationId)))
            {
                throw new CatalogException("Operation IDs must be non-empty and unique within a module.");
            }
        }

        HashSet<string> profileIds = new(StringComparer.Ordinal);
        if (profiles.Profiles.Any(profile => string.IsNullOrWhiteSpace(profile.Id) || !profileIds.Add(profile.Id) ||
                                             profile.ModuleIds.Any(id => !moduleIds.Contains(id))))
        {
            throw new CatalogException("Profile IDs or module references are invalid.");
        }
    }

    private async Task<JsonElement> RunPreflightAsync(Stream output, string requestId, CancellationToken cancellationToken)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string powerShell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell))
        {
            throw new CatalogException("Windows PowerShell 5.1 was not found at its system path.");
        }

        string reportPath = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools-preflight-{Guid.NewGuid():N}.json");
        ProcessStartInfo startInfo = new()
        {
            FileName = powerShell,
            WorkingDirectory = _contentRoot.RootPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(_contentRoot.ToolkitPath);
        startInfo.ArgumentList.Add("-Validate");
        startInfo.ArgumentList.Add("-ReportPath");
        startInfo.ArgumentList.Add(reportPath);

        await WriteEventAsync(output, new EngineEvent
        {
            RequestId = requestId,
            EventType = EngineEventType.Log,
            TimestampUtc = DateTimeOffset.UtcNow,
            Level = EngineLogLevel.Information,
            Message = "Starting the checked read-only preflight worker."
        }, cancellationToken).ConfigureAwait(false);

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Preflight worker did not start.");
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(standardOutput, standardError).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            throw new TimeoutException();
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        try
        {
            if (process.ExitCode is not (0 or 2) || !File.Exists(reportPath))
            {
                throw new InvalidOperationException("Preflight worker failed to produce a report.");
            }

            string reportJson = await File.ReadAllTextAsync(reportPath, cancellationToken).ConfigureAwait(false);
            using JsonDocument report = JsonDocument.Parse(reportJson, new JsonDocumentOptions
            {
                MaxDepth = ProtocolConstants.MaximumJsonDepth
            });
            return report.RootElement.Clone();
        }
        finally
        {
            try { File.Delete(reportPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Runs one of the checked read-only queries implemented by the PowerShell engine
    /// (engine-api.ps1). The action name is chosen by the host from a closed set, never taken
    /// from the caller, so a client cannot ask the worker to run arbitrary commands.
    /// Results are exchanged through a UTF-8 file: non-ASCII adapter names break when passed
    /// through a console pipe whose code page differs from the writer's.
    /// </summary>
    private async Task<JsonElement> RunReadOnlyApiAsync(Stream output, string requestId, string apiAction,
        CancellationToken cancellationToken)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string powerShell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell))
        {
            throw new CatalogException("Windows PowerShell 5.1 was not found at its system path.");
        }

        string outputPath = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools-api-{Guid.NewGuid():N}.json");
        ProcessStartInfo startInfo = new()
        {
            FileName = powerShell,
            WorkingDirectory = _contentRoot.RootPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(_contentRoot.EngineApiPath);
        startInfo.ArgumentList.Add("-Action");
        startInfo.ArgumentList.Add(apiAction);
        startInfo.ArgumentList.Add("-OutputPath");
        startInfo.ArgumentList.Add(outputPath);

        await WriteEventAsync(output, new EngineEvent
        {
            RequestId = requestId,
            EventType = EngineEventType.Log,
            TimestampUtc = DateTimeOffset.UtcNow,
            Level = EngineLogLevel.Information,
            Message = $"Running checked read-only query {apiAction}."
        }, cancellationToken).ConfigureAwait(false);

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Read-only worker did not start.");
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(standardOutput, standardError).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            throw new TimeoutException();
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        try
        {
            if (!File.Exists(outputPath))
            {
                throw new InvalidOperationException($"Read-only query {apiAction} produced no result (exit code {process.ExitCode}).");
            }

            string json = await File.ReadAllTextAsync(outputPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = ProtocolConstants.MaximumJsonDepth
            });

            // The worker reports its own failures through the same channel.
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("ok", out JsonElement okElement) &&
                okElement.ValueKind == JsonValueKind.False)
            {
                string detail = document.RootElement.TryGetProperty("error", out JsonElement errorElement)
                    ? errorElement.GetString() ?? "unknown error"
                    : "unknown error";
                throw new InvalidOperationException($"Read-only query {apiAction} failed: {detail}");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"Read-only query {apiAction} exited with code {process.ExitCode}.");
            }

            return document.RootElement.Clone();
        }
        finally
        {
            try { File.Delete(outputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Outcome of a mutating request, as reported by the checked execution worker.</summary>
    private readonly record struct MutatingOutcome(bool Ok, JsonElement? Data, EngineErrorCode ErrorCode, string Message);

    /// <summary>
    /// Runs Apply / Rollback / CreateRestorePoint through the checked PowerShell execution worker.
    /// <para>
    /// The host validates the selection itself before spawning anything (unknown, locked and
    /// unconfirmed high-risk modules are rejected at this boundary), then the worker re-validates.
    /// The caller can never influence which script runs or pass arbitrary commands: the action maps
    /// to a closed set of arguments, and module IDs are resolved against the loaded catalog.
    /// </para>
    /// <para>
    /// Progress events are streamed while the worker runs so the UI can show which module is being
    /// processed; the final result is exchanged through a UTF-8 file for the same
    /// encoding-safety reason as the read-only queries.
    /// </para>
    /// </summary>
    private async Task<MutatingOutcome> RunMutatingRequestAsync(Stream output, EngineRequest request,
        DateTimeOffset started, CancellationToken cancellationToken)
    {
        CatalogDocument catalog = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);

        string action = request.Action switch
        {
            EngineAction.Apply => "Apply",
            EngineAction.Rollback => "Rollback",
            _ => "CreateRestorePoint"
        };

        if (request.Action != EngineAction.CreateRestorePoint)
        {
            // 回滚既可以按模块（最近一次），也可以按事务 ID（历史页）；两者都为空才拒绝。
            if (request.ModuleIds.Count == 0 && request.JournalEntryIds.Count == 0)
            {
                return new MutatingOutcome(false, null, EngineErrorCode.InvalidRequest,
                    "InvalidRequest: neither modules nor journal entries were selected.");
            }

            // 事务 ID 必须能被解析，避免把畸形 ID 传给执行入口。
            foreach (string entryId in request.JournalEntryIds)
            {
                if (!Guid.TryParseExact(entryId, "D", out _))
                {
                    return new MutatingOutcome(false, null, EngineErrorCode.InvalidRequest,
                        "InvalidRequest: a journal entry id is not a valid GUID.");
                }
            }

            foreach (string moduleId in request.ModuleIds)
            {
                CatalogModule? module = catalog.Modules.FirstOrDefault(module =>
                    string.Equals(module.Id, moduleId, StringComparison.OrdinalIgnoreCase));
                if (module is null)
                {
                    return new MutatingOutcome(false, null, EngineErrorCode.InvalidRequest,
                        $"InvalidRequest: unknown module id '{moduleId}'.");
                }

                if (module.Locked)
                {
                    return new MutatingOutcome(false, null, EngineErrorCode.InvalidRequest,
                        $"InvalidRequest: module '{moduleId}' is locked because it cannot be fully reverted.");
                }

                if (request.Action == EngineAction.Apply && module.NeedConfirm &&
                    !request.ConfirmedRiskIds.Contains(moduleId, StringComparer.OrdinalIgnoreCase))
                {
                    return new MutatingOutcome(false, null, EngineErrorCode.InvalidRequest,
                        $"InvalidRequest: module '{moduleId}' is high risk and must be confirmed explicitly.");
                }
            }
        }

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string powerShell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell))
        {
            return new MutatingOutcome(false, null, EngineErrorCode.InternalError,
                "InternalError: Windows PowerShell 5.1 was not found.");
        }

        string eventPath = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools-exec-{Guid.NewGuid():N}.jsonl");
        string resultPath = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools-exec-{Guid.NewGuid():N}.json");
        List<string> optionsFiles = [];
        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = powerShell,
                WorkingDirectory = _contentRoot.RootPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            startInfo.ArgumentList.Add("-NoLogo");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(_contentRoot.EngineExecPath);
            startInfo.ArgumentList.Add("-Action");
            startInfo.ArgumentList.Add(action);
            startInfo.ArgumentList.Add("-RestorePointPolicy");
            startInfo.ArgumentList.Add(request.RestorePointPolicy switch
            {
                RestorePointPolicy.Required => "Required",
                RestorePointPolicy.Skip => "Skip",
                _ => "AttemptAndContinueOnFailure"
            });
            startInfo.ArgumentList.Add("-EventPath");
            startInfo.ArgumentList.Add(eventPath);
            startInfo.ArgumentList.Add("-ResultPath");
            startInfo.ArgumentList.Add(resultPath);
            startInfo.ArgumentList.Add("-RequestId");
            startInfo.ArgumentList.Add(request.RequestId);
            if (!string.IsNullOrWhiteSpace(request.TargetUserSid))
            {
                startInfo.ArgumentList.Add("-TargetUserSid");
                startInfo.ArgumentList.Add(request.TargetUserSid);
            }

            // 数组参数必须**拼成一个 token**（逗号分隔）传过去，不能一个 id 一个参数。
            // engine-exec.ps1 是 `powershell -File` 启动的脚本，它的 `[string[]]$ModuleIds` 只会绑定紧跟的
            // 第一个值，剩下的会被当成**位置参数**落到下一个参数上——实测第二个模块 id 被绑成了事务 ID，
            // 报「账本中不存在事务: GAM-03」。界面此前从来没有一次提交多个模块，这条路径一直没被执行到；
            // 预设「一键应用」与历史页的批量回滚都会走它。
            if (request.ModuleIds.Count > 0)
            {
                startInfo.ArgumentList.Add("-ModuleIds");
                startInfo.ArgumentList.Add(string.Join(",", request.ModuleIds));
            }

            // 历史页按不可变事务 ID 回滚：执行入口据此定位记录，不按模块猜“最近一次”。
            if (request.JournalEntryIds.Count > 0)
            {
                startInfo.ArgumentList.Add("-JournalEntryIds");
                startInfo.ArgumentList.Add(string.Join(",", request.JournalEntryIds));
            }

            if (request.ConfirmedRiskIds.Count > 0)
            {
                startInfo.ArgumentList.Add("-ConfirmedRiskIds");
                startInfo.ArgumentList.Add(string.Join(",", request.ConfirmedRiskIds));
            }

            // 交互式选项（DNS 网卡与服务器、AppX 勾选的包）以 operationId 为键，经文件传入：
            // 命令行会引入引号与编码问题，而这些选项包含服务器地址与应用名。
            if (request.Options.Count > 0)
            {
                string optionsPath = Path.Combine(Path.GetTempPath(), $"BaiWindowsTools-options-{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(optionsPath,
                    JsonSerializer.Serialize(request.Options, ContractJson.Options), Encoding.UTF8, cancellationToken)
                    .ConfigureAwait(false);
                startInfo.ArgumentList.Add("-OptionsPath");
                startInfo.ArgumentList.Add(optionsPath);
                optionsFiles.Add(optionsPath);
            }

            await WriteEventAsync(output, new EngineEvent
            {
                RequestId = request.RequestId,
                EventType = EngineEventType.Log,
                TimestampUtc = DateTimeOffset.UtcNow,
                Level = EngineLogLevel.Information,
                Message = $"Starting the checked execution worker for {action}."
            }, cancellationToken).ConfigureAwait(false);

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Execution worker did not start.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);

            // Restore-point creation plus several modules can legitimately take a while.
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));

            Task forward = ForwardWorkerEventsAsync(output, request.RequestId, eventPath, process, timeout.Token);

            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                await forward.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process);
                return new MutatingOutcome(false, null, EngineErrorCode.TimedOut,
                    "TimedOut: the execution worker exceeded its time limit. " + InterruptedLedgerNotice);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }

            if (!File.Exists(resultPath))
            {
                string detail = (await stderr.ConfigureAwait(false)).Trim();
                return new MutatingOutcome(false, null, EngineErrorCode.OperationFailed,
                    $"OperationFailed: the execution worker produced no result (exit code {process.ExitCode}). {detail}");
            }

            string json = await File.ReadAllTextAsync(resultPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = ProtocolConstants.MaximumJsonDepth
            });
            JsonElement root = document.RootElement.Clone();

            bool ok = root.TryGetProperty("ok", out JsonElement okElement) && okElement.ValueKind == JsonValueKind.True;
            if (ok)
            {
                return new MutatingOutcome(true, root, EngineErrorCode.None, string.Empty);
            }

            string errorCode = root.TryGetProperty("errorCode", out JsonElement codeElement)
                ? codeElement.GetString() ?? "OperationFailed"
                : "OperationFailed";
            return new MutatingOutcome(false, root, MapWorkerErrorCode(errorCode),
                $"OperationFailed: {ResolveWorkerFailureDetail(root)}");
        }
        finally
        {
            try { File.Delete(eventPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(resultPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (string optionsFile in optionsFiles)
            {
                try { File.Delete(optionsFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// 取工作进程的失败原因。
    ///
    /// 顶层 <c>error</c> 只有请求级拒绝（Fail-Request）才会写；模块级失败（例如“该模块已有未回滚
    /// 记录，请先 Rollback”）把原因放在 <c>errors[]</c> 与 <c>modules[].operations[].detail</c>。
    /// 只读 error 会让界面把它显示成一句毫无信息量的“execution failed”，用户看不出该怎么办，
    /// 因此这里按 顶层 error → errors[] → 第一个失败操作的 detail 依次回落。
    /// </summary>
    private static string ResolveWorkerFailureDetail(JsonElement root)
    {
        if (root.TryGetProperty("error", out JsonElement errorElement) &&
            errorElement.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(errorElement.GetString()))
        {
            return errorElement.GetString()!;
        }

        if (root.TryGetProperty("errors", out JsonElement errorsElement) && errorsElement.ValueKind == JsonValueKind.Array)
        {
            List<string> messages = [];
            foreach (JsonElement item in errorsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    messages.Add(item.GetString()!);
                }
            }

            if (messages.Count > 0)
            {
                return string.Join(" ", messages);
            }
        }

        if (root.TryGetProperty("modules", out JsonElement modulesElement) && modulesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement module in modulesElement.EnumerateArray())
            {
                if (!module.TryGetProperty("operations", out JsonElement operations) ||
                    operations.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement operation in operations.EnumerateArray())
                {
                    if (operation.TryGetProperty("ok", out JsonElement okFlag) &&
                        okFlag.ValueKind == JsonValueKind.False &&
                        operation.TryGetProperty("detail", out JsonElement detailElement) &&
                        detailElement.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(detailElement.GetString()))
                    {
                        return detailElement.GetString()!;
                    }
                }
            }
        }

        return "execution failed";
    }

    /// <summary>Maps the worker's stable error codes onto the protocol error codes.</summary>
    private static EngineErrorCode MapWorkerErrorCode(string workerCode) => workerCode switch
    {
        "UnknownModule" => EngineErrorCode.InvalidRequest,
        "ModuleLocked" => EngineErrorCode.InvalidRequest,
        "ConfirmationRequired" => EngineErrorCode.InvalidRequest,
        "InteractiveOptionsRequired" => EngineErrorCode.InvalidRequest,
        "TargetUserMismatch" => EngineErrorCode.Unauthorized,
        "ConditionNotMet" => EngineErrorCode.InvalidRequest,
        // 事务类拒绝同样是“请求指定的对象不允许操作”，与上面几个同类；漏掉会让历史页
        // 请求回滚一条已还原的事务时收到 OperationFailed，看起来像“执行失败”而不是“请求无效”。
        "UnknownTransaction" => EngineErrorCode.InvalidRequest,
        "InvalidTransaction" => EngineErrorCode.InvalidRequest,
        "TransactionNotRollbackable" => EngineErrorCode.InvalidRequest,
        "CatalogInvalid" => EngineErrorCode.CatalogInvalid,
        "RestorePointFailed" => EngineErrorCode.OperationFailed,
        _ => EngineErrorCode.OperationFailed
    };

    /// <summary>Streams the worker's JSONL progress file to the caller while the worker runs.</summary>
    private static async Task ForwardWorkerEventsAsync(Stream output, string requestId, string eventPath,
        Process process, CancellationToken cancellationToken)
    {
        long position = 0;
        List<string> pending = [];
        while (!process.HasExited)
        {
            ReadNewEventLines(eventPath, ref position, pending);
            foreach (string line in pending)
            {
                await ForwardWorkerEventAsync(output, requestId, line, cancellationToken).ConfigureAwait(false);
            }

            pending.Clear();
            try
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Drain whatever the worker wrote between the last poll and exit.
        ReadNewEventLines(eventPath, ref position, pending);
        foreach (string line in pending)
        {
            await ForwardWorkerEventAsync(output, requestId, line, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ReadNewEventLines(string eventPath, ref long position, List<string> sink)
    {
        if (!File.Exists(eventPath))
        {
            return;
        }

        try
        {
            using FileStream stream = new(eventPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= position)
            {
                return;
            }

            stream.Seek(position, SeekOrigin.Begin);
            using StreamReader reader = new(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    sink.Add(line);
                }
            }

            position = stream.Position;
        }
        catch (IOException)
        {
            // The worker may be mid-write; the next poll picks the line up.
        }
    }

    private static async Task ForwardWorkerEventAsync(Stream output, string requestId, string jsonLine,
        CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(jsonLine, new JsonDocumentOptions
            {
                MaxDepth = ProtocolConstants.MaximumJsonDepth
            });
            JsonElement root = document.RootElement;
            string eventName = root.TryGetProperty("eventType", out JsonElement nameElement)
                ? nameElement.GetString() ?? "Log"
                : "Log";

            // The host already announced acceptance; do not duplicate it.
            if (string.Equals(eventName, "RequestAccepted", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            EngineEventType eventType = Enum.TryParse(eventName, ignoreCase: true, out EngineEventType parsed)
                ? parsed
                : EngineEventType.Log;

            string message = root.TryGetProperty("message", out JsonElement messageElement)
                ? messageElement.GetString() ?? string.Empty
                : string.Empty;
            EngineLogLevel level = root.TryGetProperty("level", out JsonElement levelElement) &&
                                   string.Equals(levelElement.GetString(), "Error", StringComparison.OrdinalIgnoreCase)
                ? EngineLogLevel.Error
                : EngineLogLevel.Information;
            string? moduleId = root.TryGetProperty("moduleId", out JsonElement moduleElement)
                ? moduleElement.GetString()
                : null;

            await WriteEventAsync(output, new EngineEvent
            {
                RequestId = requestId,
                EventType = eventType,
                TimestampUtc = DateTimeOffset.UtcNow,
                Level = level,
                Message = string.IsNullOrEmpty(moduleId) ? message : $"[{moduleId}] {message}"
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            // A partially written line is retried on the next poll because we only advance
            // the read position past complete lines.
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static Task WriteCompletedAsync(Stream output, EngineRequest request, DateTimeOffset started,
        JsonElement? data, CancellationToken cancellationToken)
    {
        DateTimeOffset completed = DateTimeOffset.UtcNow;
        return WriteEventAsync(output, new EngineEvent
        {
            RequestId = request.RequestId,
            EventType = EngineEventType.RequestCompleted,
            TimestampUtc = completed,
            Message = "Request completed.",
            Result = new EngineRequestResult
            {
                RequestId = request.RequestId,
                Action = request.Action,
                Status = ExecutionStatus.Succeeded,
                StartedAtUtc = started,
                CompletedAtUtc = completed,
                Data = data
            }
        }, cancellationToken);
    }

    private static Task WriteFailureAsync(Stream output, string requestId, EngineAction? action,
        EngineErrorCode code, string message, DateTimeOffset started, CancellationToken cancellationToken)
    {
        DateTimeOffset completed = DateTimeOffset.UtcNow;
        return WriteEventAsync(output, new EngineEvent
        {
            RequestId = requestId,
            EventType = EngineEventType.RequestFailed,
            TimestampUtc = completed,
            ErrorCode = code,
            Message = message,
            Result = action is null ? null : new EngineRequestResult
            {
                RequestId = requestId,
                Action = action.Value,
                Status = code == EngineErrorCode.Cancelled ? ExecutionStatus.Cancelled : ExecutionStatus.Failed,
                StartedAtUtc = started,
                CompletedAtUtc = completed,
                ErrorCode = code,
                Message = message
            }
        }, cancellationToken);
    }

    private static async Task WriteFailureWithoutCancellationAsync(Stream output, string requestId,
        EngineAction action, EngineErrorCode code, string message, DateTimeOffset started)
    {
        try
        {
            await WriteFailureAsync(output, requestId, action, code, message, started, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
    }

    public static async Task WriteEventAsync(Stream output, EngineEvent engineEvent, CancellationToken cancellationToken)
    {
        engineEvent.EnsureUtc();
        engineEvent.Result?.EnsureUtc();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(engineEvent, ContractJson.Options);
        await output.WriteAsync(json, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal enum NonceVerification
{
    Match,
    Mismatch,
    InvalidEnvelope
}

public sealed class CatalogException : Exception
{
    public CatalogException(string message) : base(message) { }
    public CatalogException(string message, Exception innerException) : base(message, innerException) { }
}
