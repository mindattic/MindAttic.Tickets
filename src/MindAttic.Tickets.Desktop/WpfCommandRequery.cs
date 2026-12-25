using System.Windows.Input;
using MindAttic.Tickets.Desktop.Ui;

namespace MindAttic.Tickets.Desktop;

/// <summary>WPF's <see cref="CommandManager"/>, which also suggests it as focus moves and on input, and holds its handlers weakly.</summary>
public sealed class WpfCommandRequery : ICommandRequery
{
    public event EventHandler? Suggested
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public void Suggest() => CommandManager.InvalidateRequerySuggested();
}
