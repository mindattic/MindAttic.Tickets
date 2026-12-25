using System.Windows.Input;

namespace MindAttic.Tickets.Desktop.Ui;

/// <summary>An <see cref="ICommand"/> from a delegate, with or without a parameter, that needs no WPF. Always enabled without
/// <c>canExecute</c>; with it, asked again whenever <see cref="CommandRequery"/> suggests it.</summary>
public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute()) { }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandRequery.Current.Suggested += value;
        remove => CommandRequery.Current.Suggested -= value;
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => execute(parameter);
}
