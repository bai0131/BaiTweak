using System.Collections.ObjectModel;
using System.Windows;
using BaiWindowsTools.App.Infrastructure;
using Microsoft.Win32;

namespace BaiWindowsTools.App.Services;

/// <summary>
/// 当前生效的主题，供窗口这类拿不到 ViewModel 的地方（对话框、标题栏）读取。
/// 由 <see cref="ThemeManager"/> 在每次应用主题后写入，别处只读。
/// </summary>
internal static class CurrentTheme
{
    public static bool IsDark { get; internal set; }
}

/// <summary>
/// 主题的解析与应用。三档选择（跟随系统 / 浅色 / 深色）统一在这里裁决。
/// <para>
/// 切换靠整份替换调色板字典实现，样式里一律用 DynamicResource 引色，因此不需要重建窗口。
/// 调色板里少一个键不会有编译错误，只会在运行时静默回落成默认值 —— 所以两套调色板的键
/// 必须逐一对齐，<c>--ui-selfcheck</c> 里的调色板探针就是防这个的。
/// </para>
/// </summary>
public sealed class ThemeManager
{
    private const string LightPaletteSource = "Themes/Palette.Light.xaml";
    private const string DarkPaletteSource = "Themes/Palette.Dark.xaml";
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValueName = "AppsUseLightTheme";

    private readonly UiPreferencesStore _store;
    private readonly Func<bool> _systemUsesLightTheme;
    private readonly List<string> _pendingWarnings = [];

    public ThemeManager(UiPreferencesStore store, Func<bool>? systemUsesLightTheme = null)
    {
        _store = store;
        _systemUsesLightTheme = systemUsesLightTheme ?? ReadSystemUsesLightTheme;
    }

    /// <summary>
    /// 上报界面偏好读写问题的地方（外壳错误横幅）。启动阶段横幅还不存在，此时为 null，
    /// 消息先缓存，由 <see cref="DrainPendingWarnings"/> 取走 —— 不静默丢掉。
    /// </summary>
    public Action<string>? ReportError { get; set; }

    /// <summary>主题选择或实际生效的深浅色发生变化时触发。</summary>
    public event EventHandler? Changed;

    /// <summary>用户的选择（可能是「跟随系统」）。</summary>
    public ThemeOption Option { get; private set; } = ThemeOption.System;

    /// <summary>当前实际生效的是不是深色（「跟随系统」时由系统决定）。</summary>
    public bool IsDark { get; private set; }

    public string PreferencesPath => _store.Path;

    /// <summary>取走启动阶段缓存的上报消息（取后清空）。</summary>
    public IReadOnlyList<string> DrainPendingWarnings()
    {
        if (_pendingWarnings.Count == 0)
        {
            return [];
        }

        string[] pending = [.. _pendingWarnings];
        _pendingWarnings.Clear();
        return pending;
    }

    private void Report(string message)
    {
        if (ReportError is { } report)
        {
            report(message);
            return;
        }

        _pendingWarnings.Add(message);
    }

    /// <summary>启动时调用：读取偏好并应用。不写回文件。</summary>
    public void Load()
    {
        Option = _store.LoadTheme();
        if (_store.LoadWarning is { Length: > 0 } warning)
        {
            Report($"界面偏好文件无法读取，已按默认主题启动：{warning}");
        }

        Apply();
    }

    /// <summary>用户显式选择主题：立即应用并持久化。保存失败会如实上报，不假装成功。</summary>
    public void SetOption(ThemeOption option)
    {
        Option = option;
        Apply();

        if (!_store.TrySaveTheme(option, out string? error))
        {
            Report($"界面偏好无法保存（下次启动会回到默认主题）：{error}");
        }
    }

    /// <summary>浅色/深色之间切换；当前是「跟随系统」时切到实际生效主题的反面。</summary>
    public void ToggleLightDark() => SetOption(IsDark ? ThemeOption.Light : ThemeOption.Dark);

    /// <summary>系统主题变化时调用（WM_SETTINGCHANGE）。只有「跟随系统」需要跟着动。</summary>
    public void OnSystemThemeChanged()
    {
        if (Option != ThemeOption.System)
        {
            return;
        }

        Apply();
    }

    private void Apply()
    {
        IsDark = Option switch
        {
            ThemeOption.Dark => true,
            ThemeOption.Light => false,
            _ => !_systemUsesLightTheme(),
        };

        CurrentTheme.IsDark = IsDark;
        ApplyPalette(IsDark);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void ApplyPalette(bool dark)
    {
        Application? application = Application.Current;
        if (application is null)
        {
            // 无 Application（单元测试）：只更新状态，不动资源。
            return;
        }

        ResourceDictionary palette = new()
        {
            Source = new Uri(dark ? DarkPaletteSource : LightPaletteSource, UriKind.Relative),
        };

        Collection<ResourceDictionary> merged = application.Resources.MergedDictionaries;
        int index = IndexOfPalette(merged);
        if (index < 0)
        {
            merged.Insert(0, palette);
            return;
        }

        merged[index] = palette;
    }

    private static int IndexOfPalette(Collection<ResourceDictionary> merged)
    {
        for (int index = 0; index < merged.Count; index++)
        {
            string? source = merged[index].Source?.OriginalString;
            if (source is not null && source.Contains("Palette.", StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// 读系统「应用」的深浅色（HKCU，当前用户下的只读查询，不触发 UAC）。
    /// 读不到时按浅色处理：宁可回落到本程序原本的样子，也不要凭空变深。
    /// </summary>
    public static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            if (key?.GetValue(AppsUseLightThemeValueName) is int value)
            {
                return value != 0;
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // 落到下面的默认值。
        }

        return true;
    }
}
