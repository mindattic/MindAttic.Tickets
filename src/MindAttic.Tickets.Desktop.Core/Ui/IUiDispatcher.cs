namespace MindAttic.Tickets.Desktop.Ui;

/// <summary>The UI thread, for work that comes in on another one (a database watch, the message bus).</summary>
public interface IUiDispatcher
{
    /// <summary>Queues <paramref name="action"/> to run on the UI thread, behind input and drawing, and returns at once.</summary>
    void Post(Action action);
}
