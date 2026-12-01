using System.Windows;
using System.Windows.Input;
using MindAttic.Components.Wpf.Controls;
using MindAttic.Tickets.Desktop.Bus;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Desktop.ViewModels;

namespace MindAttic.Tickets.Desktop;

/// <summary>
/// Tickets Desktop: every repo's tickets from the ticket database, to browse, approve, reject, reorder and change.
/// One window per user: a second start brings the first one forward, handing it its <c>--ticket</c> if it has one
/// (<see cref="Program"/> does that before this app is built).
/// <c>--root DIR</c> picks the workspace; <c>--ticket ID</c> selects that ticket and opens its detail pane (the
/// Orchestrator dashboard's ticket links start it this way, when it isn't on the app bus to ask it there); <c>--high-contrast</c> forces the high-contrast colours (to check them without changing the Windows theme).
/// </summary>
public partial class App : Application
{
    // WCAG 1.4.13: a tooltip stays up until the pointer or focus leaves or Esc is pressed, rather than vanishing after 5s.
    static App() => MaToolTips.KeepOpen();

    private readonly CancellationTokenSource stopListening = new();
    private IDisposable? highContrast;
    private RoadmapWindow? roadmap;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var ticket = TicketHandoff.TicketArg(e.Args);
        TicketsLog.Start("Desktop");
        var log = TicketsLog.For("App");
        DispatcherUnhandledException += (_, x) => { log.Fatal(x.Exception, "Unhandled on the UI thread"); x.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, x) => log.Fatal(x.ExceptionObject as Exception, "Unhandled");
        TaskScheduler.UnobservedTaskException += (_, x) => log.Error(x.Exception, "Unobserved task exception");

        var args = e.Args;
        var at = Array.FindIndex(args, a => a.Equals("--root", StringComparison.OrdinalIgnoreCase));
        var root = at >= 0 && at + 1 < args.Length ? args[at + 1] : Workspace.DefaultRoot;
        highContrast = MaHighContrast.Track(this, force: args.Contains("--high-contrast", StringComparer.OrdinalIgnoreCase),
            backgrounds: ["MaPane", "MaChanged"],
            foregrounds: ["FieldBorder", "StateApproved", "StateProposed", "StateRejected", "StateOpen", "StateClosed", "StateWontDo"]);

        log.Information("Started {Version} on {Root}{Ticket}", typeof(App).Assembly.GetName().Version, root,
            ticket is null ? "" : $", opening {ticket}");
        var model = new MainViewModel(new TicketStore(root), DesktopSettings.Load());
        var window = new MainWindow(model, ticket);
        MainWindow = window;
        model.RoadmapRequested += (repo, id) => ShowRoadmap(window, model, repo, id);
        window.InputBindings.Add(new KeyBinding(model.ShowRoadmapCommand, Key.M, ModifierKeys.Control | ModifierKeys.Shift));
        window.Show();
        window.AttachBus(new AppBusClient()); // the Orchestrator's app bus (M.TIX-T158); harmless when no daemon runs

        _ = TicketHandoff.ListenAsync(id => Dispatcher.BeginInvoke(async () =>
        {
            log.Information("Handed {Ticket} by a second start", id);
            await window.OpenTicketAsync(id);
        }), stopListening.Token);
    }

    /// <summary>The Roadmap window (M.TIX-T541): one, opened beside the main window and brought forward when asked again, at
    /// <paramref name="repo"/> or ticket <paramref name="id"/> when given.</summary>
    private void ShowRoadmap(MainWindow owner, MainViewModel model, string? repo, string? id)
    {
        if (roadmap is null)
        {
            roadmap = new RoadmapWindow(model.Roadmap, async t => { owner.Activate(); await owner.OpenTicketAsync(t); }) { Owner = owner };
            roadmap.Closed += (_, _) => roadmap = null;
            roadmap.Show();
        }
        if (roadmap.WindowState == WindowState.Minimized) roadmap.WindowState = WindowState.Normal;
        roadmap.Activate();
        if (repo is not null || id is not null) model.Roadmap.Open(repo, id);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stopListening.Cancel();
        highContrast?.Dispose();
        TicketsLog.Stop();
        base.OnExit(e);
    }
}
