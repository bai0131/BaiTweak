using System.IO;
using System.Text.Json;

namespace BaiWindowsTools.App.Infrastructure;

/// <summary>主题选择：跟随系统 / 固定浅色 / 固定深色。</summary>
public enum ThemeOption
{
    System,
    Light,
    Dark,
}

/// <summary>主题取值的解析与显示文案。存储值刻意用小写英文，便于手工查看与迁移。</summary>
public static class ThemeOptions
{
    public const string SystemValue = "system";
    public const string LightValue = "light";
    public const string DarkValue = "dark";

    /// <summary>
    /// 无法识别的取值按「跟随系统」处理而不是抛错：偏好文件被改坏不该让界面起不来。
    /// 调用方通过 <see cref="UiPreferencesStore.LoadWarning"/> 得知发生过回落，并如实上报。
    /// </summary>
    public static ThemeOption Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        LightValue => ThemeOption.Light,
        DarkValue => ThemeOption.Dark,
        _ => ThemeOption.System,
    };

    public static string ToStorageValue(ThemeOption option) => option switch
    {
        ThemeOption.Light => LightValue,
        ThemeOption.Dark => DarkValue,
        _ => SystemValue,
    };

    public static string ToDisplayText(ThemeOption option) => option switch
    {
        ThemeOption.Light => "浅色",
        ThemeOption.Dark => "深色",
        _ => "跟随系统",
    };
}

/// <summary>
/// 界面偏好文件（当前只有主题）。这是本程序唯一由界面自己写入的文件，而且刻意与系统状态、
/// 回滚账本无关：它只影响外观，丢了就回到默认主题，不会影响任何已应用到系统的改动。
/// </summary>
public sealed class UiPreferencesStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _path;

    public UiPreferencesStore(string path) => _path = path;

    /// <summary>偏好文件的实际路径（设置页会把它显示给用户）。</summary>
    public string Path => _path;

    /// <summary>上一次读取失败的原因；成功时为 null。</summary>
    public string? LoadWarning { get; private set; }

    public ThemeOption LoadTheme() => Load().Theme;

    /// <summary>侧栏是否收起着启动。与主题共用同一个文件。</summary>
    public bool LoadSidebarCollapsed() => Load().SidebarCollapsed;

    /// <summary>
    /// 保存主题选择；失败时返回 false 并给出原因，由调用方上报而不是静默吞掉。
    /// <para>
    /// 内部是**读-改-写**：偏好文件现在同时存主题与侧栏状态，若直接整份覆盖，
    /// 切主题会把侧栏状态抹掉、反之亦然。
    /// </para>
    /// </summary>
    public bool TrySaveTheme(ThemeOption option, out string? error)
        => TrySave(Load() with { Theme = option }, out error);

    /// <summary>保存侧栏折叠状态。同样是读-改-写，不会碰主题字段。</summary>
    public bool TrySaveSidebarCollapsed(bool collapsed, out string? error)
        => TrySave(Load() with { SidebarCollapsed = collapsed }, out error);

    private UiPreferences Load()
    {
        LoadWarning = null;
        try
        {
            if (!File.Exists(_path))
            {
                return new UiPreferences(ThemeOption.System, SidebarCollapsed: false);
            }

            using FileStream stream = File.OpenRead(_path);
            UiPreferencesFile? file = JsonSerializer.Deserialize<UiPreferencesFile>(stream);
            return new UiPreferences(
                ThemeOptions.Parse(file?.Theme),
                file?.SidebarCollapsed ?? false);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            LoadWarning = exception.Message;
            return new UiPreferences(ThemeOption.System, SidebarCollapsed: false);
        }
    }

    private bool TrySave(UiPreferences preferences, out string? error)
    {
        try
        {
            string? directory = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using FileStream stream = File.Create(_path);
            JsonSerializer.Serialize(
                stream,
                new UiPreferencesFile
                {
                    Theme = ThemeOptions.ToStorageValue(preferences.Theme),
                    SidebarCollapsed = preferences.SidebarCollapsed,
                },
                SerializerOptions);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>偏好文件的内容。后续再加界面偏好时继续往这里加字段（读-改-写会自动保住它们）。</summary>
    private sealed record UiPreferences(ThemeOption Theme, bool SidebarCollapsed);

    private sealed class UiPreferencesFile
    {
        public string? Theme { get; set; }

        public bool? SidebarCollapsed { get; set; }
    }
}
