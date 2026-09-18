using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace BaiWindowsTools.App.Services;

/// <summary>
/// 窗口外观辅助：给**系统标题栏**上深浅色 + 系统主题变化通知。
/// 两件事都只影响显示，失败一律静默降级为系统默认外观，不抛错、不影响功能。
/// <para>
/// 注意适用范围：主窗口已经改成自绘标题栏（WindowStyle=None + shell:WindowChrome），
/// 它**不再需要** <see cref="ApplyTitleBar"/>；但确认框、DNS 选择、Appx 选择这三个对话框
/// 仍是带系统标题栏的普通窗口，它们继续靠这个方法跟随主题。
/// </para>
/// </summary>
internal static class WindowChrome
{
    private const int WmSettingChange = 0x001A;
    private const string ImmersiveColorSet = "ImmersiveColorSet";

    // Win10 2004+ 用属性 20，更早的版本只有 19。
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr windowHandle, int attribute, ref int value, int valueSize);

    /// <summary>
    /// 按当前主题设置**系统**标题栏颜色（对话框用；主窗口是自绘标题栏，不需要）。
    /// 属性 20 与 19 都不支持时保持系统外观（浅色标题栏配深色界面）
    /// —— 这是已知的降级形态，不是错误。
    /// </summary>
    public static void ApplyTitleBar(Window window)
    {
        try
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            int value = CurrentTheme.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 没有 dwmapi：不动标题栏。
        }
    }

    /// <summary>
    /// 监听 WM_SETTINGCHANGE，在系统切换深浅色时回调。
    /// 少了这条，「跟随系统」会停在启动那一刻的判断上：用户在系统里改成深色，程序却纹丝不动。
    /// 句柄尚未创建时静默跳过（调用点应在 SourceInitialized 之后）。
    /// </summary>
    public static void WatchSystemTheme(Window window, Action onSystemThemeChanged)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        HwndSource? source = HwndSource.FromHwnd(handle);
        if (source is null)
        {
            return;
        }

        source.AddHook((IntPtr _, int message, IntPtr _, IntPtr lParam, ref bool handled) =>
        {
            if (message != WmSettingChange || lParam == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            string? area = Marshal.PtrToStringUni(lParam);
            if (string.Equals(area, ImmersiveColorSet, StringComparison.Ordinal))
            {
                onSystemThemeChanged();
            }

            return IntPtr.Zero;
        });
    }
}
