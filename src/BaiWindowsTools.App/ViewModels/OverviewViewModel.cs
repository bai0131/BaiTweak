using BaiWindowsTools.App.Infrastructure;
using BaiWindowsTools.App.Services;


namespace BaiWindowsTools.App.ViewModels;

/// <summary>系统概览里「文字 + 占用条」的一行（处理器 / 内存 / 显卡）。</summary>
public sealed record SystemSpecRow(string Label, string Value, int Percent, string Level);

/// <summary>系统概览里的一行磁盘：名称、容量文字、剩余比例与告警级别。</summary>
public sealed record SystemDiskRow(string Name, string Text, int FreePercent, string Level);

/// <summary>系统概览里的纯文字行（音频、系统）。</summary>
public sealed record SystemTextRow(string Label, string Value);

/// <summary>
/// Overview page: read-only counters for the catalog and the rollback journal, the (deliberately
/// explicit) engine connection state, plus a live snapshot of this machine's hardware.
/// </summary>
public sealed class OverviewViewModel : ViewModelBase
{
    private readonly SystemInfoService _systemInfo = new();

    private int _totalModules;
    private int _categoryCount;
    private int _profileCount;
    private int _activeTransactions;
    private string _catalogVersion = string.Empty;

    // 说明：这里曾有一个 IsReadOnlyPreview => true 的属性（注释写着“执行服务尚未接通”），
    // 它没有被任何 XAML 或测试引用，且早已与事实不符——执行服务是接通并经过真机验证的。
    // 已删除，避免以后又被误当成“界面不能执行”的依据。

    /// <summary>
    /// 顶部状态行说明的是「只读查询的连通性」，而不是「界面能不能改系统」。
    /// 写操作由独立的提权执行服务完成（点 Apply / Rollback 时才出现 UAC），所以这里
    /// 不能写成「只读预览」——那会让用户以为这个工具只能看、不能改。
    /// </summary>
    public string EngineStatus => _engineConnected
        ? "已连接引擎（实时状态）"
        : "引擎只读查询未连接";

    public string EngineStatusDetail => _engineConnected
        ? "实时状态由当前用户权限下的只读查询取得；应用与回滚会另经提权执行服务完成（会弹一次 UAC）。"
        : "未能读取系统实时状态；以下内容来自模块目录、预检报告与回滚账本。";

    private bool _engineConnected;
    private int _liveActiveApplies;
    private int _liveRecoveryRequired;
    private string _restorePointText = "未检测";
    private string _liveModuleStates = "未获取";
    private string _dataLocationText = string.Empty;
    private string _liveError = string.Empty;
    private string _liveEngineVersion = string.Empty;

    /// <summary>True when live engine status was read successfully.</summary>
    public bool EngineConnected
    {
        get => _engineConnected;
        private set
        {
            if (SetProperty(ref _engineConnected, value))
            {
                OnPropertyChanged(nameof(EngineStatus));
                OnPropertyChanged(nameof(EngineStatusDetail));
            }
        }
    }

    /// <summary>Active (unreverted) applies according to the live journal.</summary>
    public int LiveActiveApplies
    {
        get => _liveActiveApplies;
        private set => SetProperty(ref _liveActiveApplies, value);
    }

    /// <summary>Transactions that need recovery.</summary>
    public int LiveRecoveryRequired
    {
        get => _liveRecoveryRequired;
        private set => SetProperty(ref _liveRecoveryRequired, value);
    }

    public string RestorePointText
    {
        get => _restorePointText;
        private set => SetProperty(ref _restorePointText, value);
    }

    public string LiveModuleStates
    {
        get => _liveModuleStates;
        private set => SetProperty(ref _liveModuleStates, value);
    }

    public string DataLocationText
    {
        get => _dataLocationText;
        private set => SetProperty(ref _dataLocationText, value);
    }

    public string LiveEngineVersion
    {
        get => _liveEngineVersion;
        private set => SetProperty(ref _liveEngineVersion, value);
    }

    public string LiveError
    {
        get => _liveError;
        private set
        {
            if (SetProperty(ref _liveError, value))
            {
                OnPropertyChanged(nameof(HasLiveError));
            }
        }
    }

    public bool HasLiveError => !string.IsNullOrEmpty(_liveError);

    private int _dnsAdapterCount;
    private int _appxCandidateCount;
    private string _appxScopeText = string.Empty;

    /// <summary>Network adapters reported by the engine (read-only).</summary>
    public int DnsAdapterCount
    {
        get => _dnsAdapterCount;
        private set => SetProperty(ref _dnsAdapterCount, value);
    }

    /// <summary>Removable AppX candidates reported by the engine (read-only).</summary>
    public int AppxCandidateCount
    {
        get => _appxCandidateCount;
        private set => SetProperty(ref _appxCandidateCount, value);
    }

    /// <summary>Enumeration scope used for the AppX candidate list (AllUsers or CurrentUser).</summary>
    public string AppxScopeText
    {
        get => _appxScopeText;
        private set => SetProperty(ref _appxScopeText, value);
    }

    /// <summary>Applies the read-only DNS adapter query result.</summary>
    public void ApplyDnsAdapters(EngineQueryResult<IReadOnlyList<DnsAdapterInfo>>? result)
    {
        if (result is { Ok: true, Value: not null })
        {
            DnsAdapterCount = result.Value.Count;
        }
    }

    /// <summary>Applies the read-only AppX candidate query result.</summary>
    public void ApplyAppxCandidates(EngineQueryResult<IReadOnlyList<AppxCandidateInfo>>? result)
    {
        if (result is { Ok: true, Value: not null })
        {
            AppxCandidateCount = result.Value.Count;
            AppxScopeText = "枚举范围：" + (result.Value.Count == 0 ? "无候选" : "当前查询结果");
        }
    }

    public int TotalModules
    {
        get => _totalModules;
        private set => SetProperty(ref _totalModules, value);
    }

    public int CategoryCount
    {
        get => _categoryCount;
        private set => SetProperty(ref _categoryCount, value);
    }

    public int ProfileCount
    {
        get => _profileCount;
        private set => SetProperty(ref _profileCount, value);
    }

    public int ActiveTransactions
    {
        get => _activeTransactions;
        private set => SetProperty(ref _activeTransactions, value);
    }

    public string CatalogVersion
    {
        get => _catalogVersion;
        private set => SetProperty(ref _catalogVersion, value);
    }

    // ===== 系统概览（只读查询本机硬件，普通权限）=====

    private IReadOnlyList<SystemSpecRow> _specRows = [];
    private IReadOnlyList<SystemDiskRow> _diskRows = [];
    private IReadOnlyList<SystemTextRow> _textRows = [];
    private string _systemInfoSummary = string.Empty;
    private string _systemInfoError = string.Empty;
    private bool _isSystemInfoLoading;

    /// <summary>处理器 / 内存 / 显卡这些「文字 + 占用条」的行。</summary>
    public IReadOnlyList<SystemSpecRow> SpecRows
    {
        get => _specRows;
        private set => SetProperty(ref _specRows, value);
    }

    /// <summary>各磁盘的容量与剩余。</summary>
    public IReadOnlyList<SystemDiskRow> DiskRows
    {
        get => _diskRows;
        private set => SetProperty(ref _diskRows, value);
    }

    /// <summary>音频与系统这类纯文字行。</summary>
    public IReadOnlyList<SystemTextRow> TextRows
    {
        get => _textRows;
        private set => SetProperty(ref _textRows, value);
    }

    /// <summary>一行摘要，例如「查看本机配置」那一行的说明。</summary>
    public string SystemInfoSummary
    {
        get => _systemInfoSummary;
        private set => SetProperty(ref _systemInfoSummary, value);
    }

    public string SystemInfoError
    {
        get => _systemInfoError;
        private set
        {
            if (SetProperty(ref _systemInfoError, value))
            {
                OnPropertyChanged(nameof(HasSystemInfoError));
            }
        }
    }

    public bool HasSystemInfoError => !string.IsNullOrEmpty(_systemInfoError);

    public bool IsSystemInfoLoading
    {
        get => _isSystemInfoLoading;
        private set => SetProperty(ref _isSystemInfoLoading, value);
    }

    /// <summary>
    /// 采集本机配置。WMI 是同步阻塞的（本机 GPU 计数器一查约 0.5 秒），
    /// 所以放到后台线程跑，UI 线程只接收结果；失败如实上报而不是塞假值。
    /// </summary>
    public async Task RefreshSystemInfoAsync()
    {
        IsSystemInfoLoading = true;
        try
        {
            SystemInfoSnapshot snapshot = await Task.Run(_systemInfo.Query).ConfigureAwait(true);
            ApplySystemInfo(snapshot);
            SystemInfoError = string.Empty;
        }
        catch (Exception exception)
        {
            SystemInfoError = "系统信息查询失败：" + exception.Message;
        }
        finally
        {
            IsSystemInfoLoading = false;
        }
    }

    /// <summary>把查询结果铺成界面上那几行。阈值：占用 ≥70% 告警、≥90% 危险；磁盘剩余 &lt;15% 告警、&lt;8% 危险。</summary>
    public void ApplySystemInfo(SystemInfoSnapshot snapshot)
    {
        // 处理器第一行给型号、第二行是占用百分比；多块显卡会连着出现多行「显卡」，
        // 连续重复的标签只在第一行显示，后面留空，免得同一列里「显卡」堆三遍。
        string lastLabel = string.Empty;
        List<SystemSpecRow> specs = [];
        void AddSpec(string label, string value, int percent)
        {
            specs.Add(new SystemSpecRow(
                string.Equals(label, lastLabel, StringComparison.Ordinal) ? string.Empty : label,
                value,
                percent,
                UsageLevel.ForUsage(percent)));
            lastLabel = label;
        }

        string processorName = snapshot.Processor.Count > 0 ? snapshot.Processor[0].Value : "不可用";
        int processorPercent = ParsePercent(snapshot.Processor.Count > 1 ? snapshot.Processor[1].Value : null) ?? 0;
        AddSpec("处理器", processorName, processorPercent);

        string memoryText = snapshot.Memory.Count > 0 ? snapshot.Memory[0].Value : "不可用";
        int memoryPercent = ParsePercent(snapshot.Memory.Count > 1 ? snapshot.Memory[1].Value : null) ?? 0;
        AddSpec("内存", memoryText, memoryPercent);

        foreach (GpuUsage gpu in snapshot.Gpus)
        {
            AddSpec("显卡", gpu.Name, gpu.UtilizationPercent);
        }

        SpecRows = specs;

        DiskRows = [.. snapshot.Disks.Select(static disk => new SystemDiskRow(
            disk.Name,
            disk.Text,
            disk.FreePercent,
            disk.IsCritical ? UsageLevel.Danger : disk.IsLow ? UsageLevel.Warn : UsageLevel.Normal))];

        List<SystemTextRow> texts =
        [
            new SystemTextRow("音频", snapshot.AudioDevices.Count == 0
                ? "未检测到音频设备"
                : string.Join("\n", snapshot.AudioDevices)),
        ];
        if (snapshot.HiddenAudioDeviceCount > 0)
        {
            texts.Add(new SystemTextRow(string.Empty,
                $"另有 {snapshot.HiddenAudioDeviceCount} 个虚拟音频设备未列出（Nahimic、NVIDIA Virtual Audio 等）"));
        }

        foreach (SystemInfoItem item in snapshot.System)
        {
            texts.Add(new SystemTextRow(item.Label, item.Value));
        }

        TextRows = texts;
        SystemInfoSummary = snapshot.Processor.Count > 0
            ? "处理器、内存、显卡、存储与音频的实时读数"
            : "未能读取本机配置";
    }

    private static int? ParsePercent(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        string trimmed = text.TrimEnd('%');
        return int.TryParse(trimmed, out int value) && value is >= 0 and <= 100 ? value : null;
    }

    /// <summary>
    /// 目录与账本的静态统计。预检报告不再参与概览页（该页已删除），
    /// 但预检数据通路仍在别处使用：模块页/自定义页会回落到预检快照。
    /// </summary>
    public void Initialize(CatalogLoadResult catalog, JournalData journal)
    {
        TotalModules = catalog.Modules?.Modules.Count ?? 0;
        CategoryCount = catalog.Modules?.Categories.Count ?? 0;
        ProfileCount = catalog.Profiles?.Profiles.Count ?? 0;
        CatalogVersion = catalog.Modules?.CatalogVersion ?? string.Empty;

        ActiveTransactions = journal.ActiveApplyCount;
    }

    /// <summary>
    /// Applies a live engine status payload (read-only query). Called by the shell after the
    /// one-shot file load so the page shows real system state instead of only file contents.
    /// </summary>
    public void ApplyLiveStatus(EngineQueryResult<IReadOnlyDictionary<string, System.Text.Json.JsonElement>>? result)
    {
        if (result is null || !result.Ok)
        {
            EngineConnected = false;
            LiveError = result?.Error ?? "未执行实时状态查询。";
            return;
        }

        IReadOnlyDictionary<string, System.Text.Json.JsonElement> status = result.Value!;
        EngineConnected = true;
        LiveError = string.Empty;
        LiveEngineVersion = ReadString(status, "engineVersion");
        DataLocationText = ReadString(status, "stateDirectory");
        CatalogVersion = ReadString(status, "catalogVersion");

        if (status.TryGetValue("journal", out System.Text.Json.JsonElement journal) &&
            journal.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            LiveActiveApplies = ReadInt(journal, "activeApplies");
            LiveRecoveryRequired = ReadInt(journal, "recoveryRequired");
        }

        RestorePointText = ReadRestorePoint(status);

        IReadOnlyDictionary<string, ModuleLiveState> states = EngineApiClient.ParseModuleStates(status);
        if (states.Count > 0)
        {
            Dictionary<string, int> byStatus = new(StringComparer.OrdinalIgnoreCase);
            foreach (ModuleLiveState state in states.Values)
            {
                byStatus[state.Status] = byStatus.GetValueOrDefault(state.Status) + 1;
            }

            List<string> parts = [];
            foreach (KeyValuePair<string, int> pair in byStatus.OrderByDescending(static pair => pair.Value))
            {
                parts.Add($"{DescribeStatusKey(pair.Key)} {pair.Value}");
            }

            LiveModuleStates = string.Join("　", parts);
        }
    }

    private static string DescribeStatusKey(string status) => status switch
    {
        "Applied" => "已应用",
        "NotApplied" => "未应用",
        "Partial" => "部分应用",
        "Locked" => "已锁定",
        "Unsupported" => "不支持",
        _ => "未知",
    };

    private static string ReadRestorePoint(IReadOnlyDictionary<string, System.Text.Json.JsonElement> status)
    {
        if (!status.TryGetValue("restorePoint", out System.Text.Json.JsonElement restorePoint) ||
            restorePoint.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return "未检测";
        }

        bool available = restorePoint.TryGetProperty("available", out System.Text.Json.JsonElement availableElement) &&
                         availableElement.ValueKind == System.Text.Json.JsonValueKind.True;
        if (!available)
        {
            return "系统还原组件不可用";
        }

        bool policyDisabled = restorePoint.TryGetProperty("policyDisabled", out System.Text.Json.JsonElement policyElement) &&
                              policyElement.ValueKind == System.Text.Json.JsonValueKind.True;
        bool protectionEnabled = restorePoint.TryGetProperty("enabled", out System.Text.Json.JsonElement enabledElement) &&
                                 enabledElement.ValueKind == System.Text.Json.JsonValueKind.True;

        // 区分“被策略禁用”与“未启用”，避免让用户以为存在可用的安全网。
        if (policyDisabled)
        {
            return "⚠ 系统还原被组策略禁用，当前无法创建还原点（工具不会擅自修改该策略）";
        }

        if (!protectionEnabled)
        {
            string reason = ReadElementString(restorePoint, "detail");
            return string.IsNullOrEmpty(reason)
                ? "⚠ 系统保护未启用，创建还原点会失败"
                : "⚠ " + reason;
        }

        string enabled = "系统保护已开启";

        if (restorePoint.TryGetProperty("lastRestorePoint", out System.Text.Json.JsonElement last) &&
            last.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            string created = ReadElementString(last, "createdAt");
            return $"{enabled}　最近还原点：{created}";
        }

        return enabled + "　尚无还原点";
    }

    private static string ReadElementString(System.Text.Json.JsonElement element, string name)
        => element.ValueKind == System.Text.Json.JsonValueKind.Object &&
           element.TryGetProperty(name, out System.Text.Json.JsonElement value) &&
           value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadString(IReadOnlyDictionary<string, System.Text.Json.JsonElement> map, string name)
        => map.TryGetValue(name, out System.Text.Json.JsonElement value) &&
           value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(System.Text.Json.JsonElement element, string name)
        => element.TryGetProperty(name, out System.Text.Json.JsonElement value) &&
           value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : 0;
}
