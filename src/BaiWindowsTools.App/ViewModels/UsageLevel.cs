namespace BaiWindowsTools.App.ViewModels;

/// <summary>
/// 概览页占用条的级别，决定条形颜色。取值是字符串而不是枚举，方便 XAML 侧直接绑定比较。
/// <para>
/// 阈值是刻意的：占用类 ≥70% 转告警、≥90% 转危险；磁盘反过来看**剩余**比例，
/// &lt;15% 告警、&lt;8% 危险。颜色只是辅助，旁边永远有数字，色觉异常下同样可读。
/// </para>
/// </summary>
public static class UsageLevel
{
    public const string Normal = "normal";

    public const string Warn = "warn";

    public const string Danger = "danger";

    /// <summary>处理器 / 内存 / 显卡的占用率。</summary>
    public static string ForUsage(int percent) => percent >= 90
        ? Danger
        : percent >= 70
            ? Warn
            : Normal;

    /// <summary>磁盘按剩余比例判级（剩余越少越危险，与占用类相反）。</summary>
    public static string ForDiskFree(int freePercent) => freePercent < 8
        ? Danger
        : freePercent < 15
            ? Warn
            : Normal;
}
