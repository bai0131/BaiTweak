using System.Windows;
using BaiWindowsTools.App.Services;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App;

/// <summary>
/// Shell window. It only hosts the navigation, the engine status line and the non-fatal error
/// banner; all behaviour lives in <see cref="MainViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        SourceInitialized += OnSourceInitialized;
        Loaded += async (_, _) => await viewModel.InitializeAsync().ConfigureAwait(true);
        StateChanged += (_, _) => UpdateMaximizeGlyph();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 标题栏改成自绘之后就不再需要给系统标题栏上色了（那件事连同 ApplyTitleBar 一起删掉）；
        // 但系统主题监听仍然要装：少了它，「跟随系统」会停在启动那一刻的判断上。
        WindowChrome.WatchSystemTheme(this, _viewModel.Theme.OnSystemThemeChanged);
    }

    /// <summary>最小化。自绘标题栏后这三个动作要自己接上。</summary>
    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>最大化 / 还原（双击标题栏由 WindowChrome 负责，走的是同一条状态）。</summary>
    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 最大化按钮的图标要跟着状态走：最大化后显示「还原」。
    /// 顺带处理最大化时那条 1px 外框——贴到屏幕边缘时它只会吃掉一个像素且看着像没对齐。
    /// </summary>
    private void UpdateMaximizeGlyph()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";

        if (ShellBorder is not null)
        {
            ShellBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
        }
    }
}
