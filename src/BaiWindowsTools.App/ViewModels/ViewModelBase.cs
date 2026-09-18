namespace BaiWindowsTools.App.ViewModels;

/// <summary>Base class for page view models; routes non-fatal errors to the shell banner.</summary>
public abstract class ViewModelBase : ObservableObject
{
    private readonly Action<string>? _reportError;

    protected ViewModelBase(Action<string>? reportError = null)
    {
        _reportError = reportError;
    }

    protected void ReportError(string message) => _reportError?.Invoke(message);
}
