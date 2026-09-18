using System.Windows;
using BaiWindowsTools.App.ViewModels;

namespace BaiWindowsTools.App.Views;

/// <summary>
/// Confirmation dialog for a mutating request. It renders whatever the view model asked for and
/// returns the user's decision; the decision logic itself lives in the view model so it stays
/// testable without a window.
/// </summary>
public partial class ConfirmationDialog : Window
{
    private readonly ExecutionConfirmationRequest _request;

    private ConfirmationDialog(ExecutionConfirmationRequest request)
    {
        _request = request;
        InitializeComponent();
        DataContext = new ConfirmationDialogContext(request);
        // 对话框也要跟着主题走：句柄创建后立刻把标题栏刷成深色。
        SourceInitialized += (_, _) => Services.WindowChrome.ApplyTitleBar(this);
    }

    /// <summary>Shows the dialog and records the decision on the request object.</summary>
    public static bool Show(Window? owner, ExecutionConfirmationRequest request)
    {
        ConfirmationDialog dialog = new(request);
        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }

        bool? result = dialog.ShowDialog();
        bool accepted = result == true;
        request.Confirmed = accepted;
        return accepted;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        _request.SkipRestorePoint = SkipRestorePointCheckBox.IsChecked == true;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>Binding surface for the XAML; keeps the request object immutable from the view's view.</summary>
    public sealed class ConfirmationDialogContext
    {
        public ConfirmationDialogContext(ExecutionConfirmationRequest request)
        {
            Title = request.Title;
            Summary = request.Summary;
            HighRiskModuleLines = request.HighRiskModuleLines;
            HasHighRisk = request.HighRiskModuleLines.Count > 0;
            NeedsRestorePoint = request.NeedsRestorePoint;
        }

        public string Title { get; }

        public string Summary { get; }

        public IReadOnlyList<string> HighRiskModuleLines { get; }

        public bool HasHighRisk { get; }

        public bool NeedsRestorePoint { get; }
    }
}
