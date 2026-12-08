// =============================================================================
// CTR.App — RelayCommand
// =============================================================================
// Lightweight ICommand for button bindings. CanExecuteChanged is wired to
// WPF's CommandManager.RequerySuggested, so the command manager re-queries
// it automatically on UI events.
// =============================================================================

using System.Windows.Input;

namespace CTR.App.UI.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => _execute();

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}
