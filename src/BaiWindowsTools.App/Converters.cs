using System.Globalization;
using System.Windows.Data;

namespace BaiWindowsTools.App;

/// <summary>Visible when the bound string is null/empty; collapsed otherwise (search watermark).</summary>
public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrEmpty(value as string) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Visible when the bound string is not null/empty.</summary>
public sealed class NotNullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrEmpty(value as string) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Visible when the bound boolean is false (negative conditions such as "report missing").</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Negates a boolean (used to disable a panel while an operation is running).</summary>
public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;
}

/// <summary>
/// 把 <see cref="ViewModels.UsageLevel"/> 的字符串级别转成调色板里的画刷。
/// <para>
/// 走转换器而不是在 XAML 里为每条占用条写一组 DataTrigger：概览页有十几条条，
/// 逐条写触发器既啰嗦又容易漏。查不到资源时返回中性灰，主题切换的瞬间也不该让界面崩。
/// </para>
/// </summary>
public sealed class UsageLevelBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // 括号不能省：`value as string switch` 会被解析成 `value as (string switch ...)`（CS8848）。
        string key = (value as string) switch
        {
            ViewModels.UsageLevel.Danger => "DangerBrush",
            ViewModels.UsageLevel.Warn => "WarningBrush",
            _ => "AccentBrush",
        };

        return System.Windows.Application.Current?.TryFindResource(key) as System.Windows.Media.Brush
               ?? System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
