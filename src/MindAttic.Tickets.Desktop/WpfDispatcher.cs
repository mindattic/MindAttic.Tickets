using System.Windows.Threading;
using MindAttic.Tickets.Desktop.Ui;

namespace MindAttic.Tickets.Desktop;

/// <summary>The window's own dispatcher, at background priority.</summary>
public sealed class WpfDispatcher(Dispatcher dispatcher) : IUiDispatcher
{
    public void Post(Action action) => dispatcher.BeginInvoke(DispatcherPriority.Background, action);
}
