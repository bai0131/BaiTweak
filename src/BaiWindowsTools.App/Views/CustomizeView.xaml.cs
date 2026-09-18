using System.Windows.Controls;

namespace BaiWindowsTools.App.Views;

/// <summary>
/// 「系统自定义」页：分组行 + 右侧控件。所有行为都在 <see cref="ViewModels.CustomizeViewModel"/> 里。
/// </summary>
public partial class CustomizeView : UserControl
{
    public CustomizeView() => InitializeComponent();
}
