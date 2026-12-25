using System.Windows.Input;

namespace MindAttic.Tickets.Desktop.Ui;

/// <summary>An <see cref="ICommand"/> from a delegate, always enabled, that needs no WPF.</summary>
public sealed class RelayCommand(Action<object?> execute) : ICommand
{
    public RelayCommand(Action execute) : this(_ => execute()) { }

    // Never raised: CanExecute never changes.
    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute(parameter);
}
