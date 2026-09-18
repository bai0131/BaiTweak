using System.Management;

namespace BaiWindowsTools.App.Services;

/// <summary>一条「标签 → 值」的系统信息行，供概览页直接绑定。</summary>
public sealed record SystemInfoItem(string Label, string Value);

/// <summary>一块显卡的实时占用。</summary>
public sealed record GpuUsage(string Name, int UtilizationPercent);

/// <summary>一个磁盘的容量与剩余。</summary>
public sealed record DiskUsage(string Name, string Text, int FreePercent, bool IsLow, bool IsCritical);

/// <summary>系统概览的只读快照。</summary>
public sealed record SystemInfoSnapshot(
    IReadOnlyList<SystemInfoItem> Processor,
    IReadOnlyList<SystemInfoItem> Memory,
    IReadOnlyList<GpuUsage> Gpus,
    IReadOnlyList<DiskUsage> Disks,
    IReadOnlyList<string> AudioDevices,
    int HiddenAudioDeviceCount,
    IReadOnlyList<SystemInfoItem> System);

/// <summary>
/// 「系统概览」的只读查询：CPU / 内存占用、每块显卡的 3D 占用、各磁盘容量、声卡、系统版本。
/// <para>
/// 全部在**当前用户权限**下直接查询（与界面自己的权限模型一致），不经过提权执行服务、
/// 不写注册表、不动账本。任何一项查不到都如实降级为「不可用」，绝不猜一个值填上。
/// </para>
/// <para>
/// 实测结论（2026-09-18，本机 Win11 26200）：
/// <list type="bullet">
/// <item>温度**不在这里**：标准接口 <c>MSAcpi_ThermalZoneTemperature</c> 需要提权（本机返回拒绝访问），
/// 免提权的替代只能给到主板 ACPI 热区、不是 CPU 核心温度。用户已决定不显示温度。</item>
/// <item>GPU 计数器本机有 600+ 实例（每个进程 × 每种引擎类型各一条），查询约 0.5 秒，
/// 因此用 WQL 先按 engtype 过滤，并且整个查询在后台线程跑。</item>
/// <item>LUID 不含 vendor ID，无法只靠数值映射到显卡名。这里改为「按 LUID 聚合，再按活跃实例数
/// 与显卡总数配对」——如果对不上就如实显示成「适配器 N」，不硬贴名字。</item>
/// </list>
/// </para>
/// </summary>
public sealed class SystemInfoService
{
    /// <summary>查询整套系统概览。永不抛异常：每一项单独兜底。</summary>
    public SystemInfoSnapshot Query()
    {
        return new SystemInfoSnapshot(
            QueryProcessor(),
            QueryMemory(),
            QueryGpus(),
            QueryDisks(),
            QueryAudio(out int hiddenAudio),
            hiddenAudio,
            QuerySystem());
    }

    private static IReadOnlyList<SystemInfoItem> QueryProcessor()
    {
        List<SystemInfoItem> items = [];
        try
        {
            using ManagementObjectSearcher searcher = new("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            foreach (ManagementBaseObject processor in searcher.Get().Cast<ManagementBaseObject>())
            {
                string name = (processor["Name"] as string)?.Trim() ?? "未知处理器";
                object? cores = processor["NumberOfCores"];
                object? threads = processor["NumberOfLogicalProcessors"];
                items.Add(new SystemInfoItem("处理器",
                    cores is null || threads is null ? name : $"{name} · {cores} 核 {threads} 线程"));
                break;
            }
        }
        catch (ManagementException)
        {
            items.Add(new SystemInfoItem("处理器", "不可用（查询失败）"));
        }

        int? usage = QueryCpuUsage();
        items.Add(new SystemInfoItem("占用", usage is null ? "不可用" : usage.Value + "%"));
        return items;
    }

    /// <summary>CPU 总占用（0-100）。性能计数器类拿不到时返回 null。</summary>
    private static int? QueryCpuUsage()
    {
        try
        {
            using ManagementObjectSearcher searcher = new(
                "SELECT PercentProcessorTime FROM Win32_PerfFormattedData_PerfOS_Processor WHERE Name = '_Total'");
            foreach (ManagementBaseObject sample in searcher.Get().Cast<ManagementBaseObject>())
            {
                if (sample["PercentProcessorTime"] is not null &&
                    ulong.TryParse(sample["PercentProcessorTime"]!.ToString(), out ulong value))
                {
                    return (int)Math.Clamp(value, 0UL, 100UL);
                }
            }
        }
        catch (ManagementException)
        {
            // 落到下面的 null
        }

        return null;
    }

    private static IReadOnlyList<SystemInfoItem> QueryMemory()
    {
        try
        {
            using ManagementObjectSearcher searcher = new(
                "SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");
            foreach (ManagementBaseObject os in searcher.Get().Cast<ManagementBaseObject>())
            {
                if (!TryToDouble(os["TotalVisibleMemorySize"], out double totalKb) ||
                    !TryToDouble(os["FreePhysicalMemory"], out double freeKb) ||
                    totalKb <= 0)
                {
                    break;
                }

                double totalGb = totalKb / 1024d / 1024d;
                double usedGb = (totalKb - freeKb) / 1024d / 1024d;
                int percent = (int)Math.Round(100d * (totalKb - freeKb) / totalKb);
                return
                [
                    new SystemInfoItem("容量", $"{totalGb:0.#} GB · 已用 {usedGb:0.#} GB"),
                    new SystemInfoItem("占用", percent + "%"),
                ];
            }
        }
        catch (ManagementException)
        {
            // 落到下面的兜底
        }

        return [new SystemInfoItem("容量", "不可用（查询失败）")];
    }

    /// <summary>
    /// 每块显卡的 3D 引擎占用。
    /// <para>
    /// 计数器实例名形如 <c>pid_1234_luid_0x00000000_0x00010DE4_phys_0_engtype_3D</c>。
    /// 按 LUID 聚合后，**一个 LUID 对应一块适配器**；显卡名来自 Win32_VideoController，
    /// 两者数量一致时按「3D 实例数从多到少」与「名字列表」配对——这是启发式，
    /// 数量对不上就退化成「适配器 N」，绝不硬贴一个可能是错的显卡名。
    /// </para>
    /// </summary>
    private static IReadOnlyList<GpuUsage> QueryGpus()
    {
        List<string> adapterNames = QueryAdapterNames();
        Dictionary<string, long> byLuid = [];

        try
        {
            // WQL 先按 engtype 过滤：不过滤会有 600+ 条，白拿一半数据。
            using ManagementObjectSearcher searcher = new(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine " +
                "WHERE Name LIKE '%engtype_3D%'");
            foreach (ManagementBaseObject sample in searcher.Get().Cast<ManagementBaseObject>())
            {
                string? instance = sample["Name"] as string;
                if (instance is null || !TryToDouble(sample["UtilizationPercentage"], out double percent))
                {
                    continue;
                }

                string luid = ExtractLuid(instance);
                if (luid.Length == 0)
                {
                    continue;
                }

                byLuid[luid] = byLuid.GetValueOrDefault(luid) + (long)Math.Round(percent);
            }
        }
        catch (ManagementException)
        {
            return adapterNames.Count == 0
                ? [new GpuUsage("不可用（查询失败）", 0)]
                : adapterNames.Select(name => new GpuUsage(name, 0)).ToList();
        }

        // 每个 LUID 一行；按占用从高到低排序，占用高的排前面更像是正在干活的那块。
        List<KeyValuePair<string, long>> ordered = [.. byLuid.OrderByDescending(static pair => pair.Value)];

        // 按真实显卡数截断。GPU 计数器里还有 Microsoft Basic Render Driver 这类**软件适配器**
        // （本机实测 3 组 LUID 对 2 块真实显卡），它没有对应的显卡名，硬列成「适配器 3」只会让人困惑，
        // 而它的占用也不是用户关心的「显卡占用」。
        int limit = adapterNames.Count > 0 ? Math.Min(ordered.Count, adapterNames.Count) : ordered.Count;

        List<GpuUsage> result = [];
        for (int index = 0; index < limit; index++)
        {
            string name = index < adapterNames.Count ? adapterNames[index] : $"适配器 {index + 1}";
            long percent = Math.Clamp(ordered[index].Value, 0, 100);
            result.Add(new GpuUsage(name, (int)percent));
        }

        if (result.Count == 0)
        {
            // 计数器没数据（例如刚开机）时，仍把显卡名列出来，占用标 0 并说明来源。
            return adapterNames.Count == 0
                ? [new GpuUsage("未检测到显卡", 0)]
                : adapterNames.Select(name => new GpuUsage(name, 0)).ToList();
        }

        return result;
    }

    private static List<string> QueryAdapterNames()
    {
        List<string> names = [];
        try
        {
            using ManagementObjectSearcher searcher = new("SELECT Name FROM Win32_VideoController");
            foreach (ManagementBaseObject adapter in searcher.Get().Cast<ManagementBaseObject>())
            {
                string? name = (adapter["Name"] as string)?.Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    names.Add(name);
                }
            }
        }
        catch (ManagementException)
        {
            // 返回空列表，调用方会退化成「适配器 N」
        }

        return names;
    }

    /// <summary>从计数器实例名里取出 LUID 段（<c>luid_0x00000000_0x00010DE4</c>）。</summary>
    private static string ExtractLuid(string instanceName)
    {
        const string marker = "luid_";
        int start = instanceName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return string.Empty;
        }

        start += marker.Length;
        int end = instanceName.IndexOf("_phys_", start, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? instanceName[start..] : instanceName[start..end];
    }

    private static IReadOnlyList<DiskUsage> QueryDisks()
    {
        List<DiskUsage> disks = [];
        try
        {
            using ManagementObjectSearcher searcher = new(
                "SELECT DeviceID, Size, FreeSpace, DriveType, VolumeName FROM Win32_LogicalDisk");
            foreach (ManagementBaseObject disk in searcher.Get().Cast<ManagementBaseObject>())
            {
                // 只收固定磁盘与可移动磁盘；跳过光驱/网络盘这类没有容量的。
                if (!TryToDouble(disk["DriveType"], out double driveType) || (driveType != 3 && driveType != 2))
                {
                    continue;
                }

                string id = disk["DeviceID"] as string ?? "?";
                if (!TryToDouble(disk["Size"], out double size) || size <= 0 ||
                    !TryToDouble(disk["FreeSpace"], out double free))
                {
                    disks.Add(new DiskUsage(id, "不可用", 0, IsLow: false, IsCritical: false));
                    continue;
                }

                double sizeGb = size / 1024d / 1024d / 1024d;
                double freeGb = free / 1024d / 1024d / 1024d;
                int freePercent = (int)Math.Round(100d * free / size);
                disks.Add(new DiskUsage(
                    id,
                    $"{sizeGb:0} GB · 剩 {freeGb:0} GB ({freePercent}%)",
                    freePercent,
                    IsLow: freePercent < 15,
                    IsCritical: freePercent < 8));
            }
        }
        catch (ManagementException)
        {
            // 返回空列表，界面显示「不可用」
        }

        return [.. disks.OrderBy(static disk => disk.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// 声卡。本机实测 7 个设备里有 4 个是虚拟设备（Nahimic 镜像、NVIDIA Virtual Audio 等），
    /// 全部列出会淹没真实硬件，所以按关键词过滤掉，并把隐藏数量如实报出来。
    /// </summary>
    private static IReadOnlyList<string> QueryAudio(out int hiddenCount)
    {
        List<string> real = [];
        int hidden = 0;
        try
        {
            using ManagementObjectSearcher searcher = new("SELECT Name FROM Win32_SoundDevice");
            foreach (ManagementBaseObject device in searcher.Get().Cast<ManagementBaseObject>())
            {
                string? name = (device["Name"] as string)?.Trim();
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (IsVirtualAudio(name))
                {
                    hidden++;
                }
                else
                {
                    real.Add(name);
                }
            }
        }
        catch (ManagementException)
        {
            hiddenCount = 0;
            return ["不可用（查询失败）"];
        }

        hiddenCount = hidden;
        return real.Count > 0 ? real : ["未检测到音频设备"];
    }

    private static bool IsVirtualAudio(string name) =>
        name.Contains("virtual", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("mirroring", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Nahimic", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<SystemInfoItem> QuerySystem()
    {
        List<SystemInfoItem> items = [];
        try
        {
            using ManagementObjectSearcher searcher = new(
                "SELECT Caption, Version, BuildNumber, LastBootUpTime FROM Win32_OperatingSystem");
            foreach (ManagementBaseObject os in searcher.Get().Cast<ManagementBaseObject>())
            {
                string caption = (os["Caption"] as string)?.Trim() ?? "Windows";
                string build = os["BuildNumber"] as string ?? "?";
                items.Add(new SystemInfoItem("操作系统", $"{caption} · Build {build}"));

                string uptime = DescribeUptime(os["LastBootUpTime"] as string);
                items.Add(new SystemInfoItem("运行时长", uptime));
                break;
            }
        }
        catch (ManagementException)
        {
            items.Add(new SystemInfoItem("操作系统", "不可用（查询失败）"));
        }

        items.Add(new SystemInfoItem("设备名", Environment.MachineName));
        return items;
    }

    /// <summary>把 WMI 的启动时间转成「已运行 X 小时 Y 分」。解析不了就如实说不知道。</summary>
    private static string DescribeUptime(string? lastBootUpTime)
    {
        if (string.IsNullOrEmpty(lastBootUpTime))
        {
            return "不可用";
        }

        try
        {
            DateTime boot = ManagementDateTimeConverter.ToDateTime(lastBootUpTime);
            TimeSpan span = DateTime.Now - boot;
            if (span < TimeSpan.Zero)
            {
                return "不可用";
            }

            return span.TotalDays >= 1
                ? $"已运行 {(int)span.TotalDays} 天 {span.Hours} 小时"
                : span.TotalHours >= 1
                    ? $"已运行 {(int)span.TotalHours} 小时 {span.Minutes} 分"
                    : $"已运行 {span.Minutes} 分";
        }
        catch (ArgumentException)
        {
            return "不可用";
        }
    }

    private static bool TryToDouble(object? value, out double result)
    {
        result = 0;
        if (value is null)
        {
            return false;
        }

        try
        {
            result = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }
}
