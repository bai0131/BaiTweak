using System.Windows.Input;

namespace BaiWindowsTools.App.ViewModels;

/// <summary>
/// Async command that never lets exceptions escape (async void Execute wraps everything in
/// try/catch and routes failures to <see cref="ExceptionRaised"/>, which the shell maps to the
/// non-fatal error banner).
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private bool _isRunning;

    public event EventHandler? CanExecuteChanged;

    /// <summary>Raised when the async body throws; never thrown back into the dispatcher.</summary>
    public event Action<Exception>? ExceptionRaised;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => !_isRunning && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _isRunning = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ExceptionRaised?.Invoke(exception);
        }
        finally
        {
            _isRunning = false;
            RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// Re-evaluates <see cref="CanExecute"/>. Public so a view model can refresh a bound button after
    /// changing the state its predicate depends on (selection, busy flag).
    /// </summary>
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
