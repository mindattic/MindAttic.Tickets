namespace MindAttic.Tickets.Desktop.Ui;

/// <summary>When commands should be asked again whether they can run.</summary>
public interface ICommandRequery
{
    event EventHandler? Suggested;

    /// <summary>Raises <see cref="Suggested"/>, now or once the UI is idle.</summary>
    void Suggest();
}

/// <summary>The app's <see cref="ICommandRequery"/>. A UI with its own (WPF's CommandManager) sets <see cref="Current"/> before
/// anything binds to a command; without one, <see cref="Suggest"/> just raises the event at once.</summary>
public static class CommandRequery
{
    public static ICommandRequery Current { get; set; } = new Immediate();

    public static void Suggest() => Current.Suggest();

    private sealed class Immediate : ICommandRequery
    {
        public event EventHandler? Suggested;
        public void Suggest() => Suggested?.Invoke(null, EventArgs.Empty);
    }
}
