using MindAttic.Tickets.Desktop;
using MindAttic.Tickets.Desktop.Bus;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Desktop.ViewModels;

namespace MindAttic.Tickets.UiHost;

/// <summary>
/// Runs the model as Tickets Desktop's window does: loads the tickets, then keeps them current from the Orchestrator's app bus while
/// it's connected and from the database file and a slow poll while it isn't. The state paths exist before the socket opens; the
/// tickets load behind it.
/// </summary>
public sealed class ModelService(ModelThread thread, MainViewModel model, ModelState state, AppBusClient bus, DesktopSettings settings)
    : IHostedService, IDisposable
{
    private readonly TimeSpan busSettle = TimeSpan.FromMilliseconds(settings.UiHostBusSettleMs);
    private readonly TimeSpan busMaxWait = TimeSpan.FromMilliseconds(settings.UiHostBusMaxWaitMs);

    // All of these are touched on the model's thread only.
    private DatabaseWatch? watch;
    private Timer? busRefresh;
    private DateTime? busFirstPending;
    private bool busConnected, stopped;

    public Task StartAsync(CancellationToken cancellationToken) => thread.RunAsync(() =>
    {
        state.Start();
        AttachBus();
        _ = LoadAsync();
        return Task.CompletedTask;
    });

    public Task StopAsync(CancellationToken cancellationToken) => thread.RunAsync(() =>
    {
        stopped = true;
        bus.Dispose();
        busRefresh?.Dispose();
        watch?.Dispose();
        return Task.CompletedTask;
    });

    public void Dispose() => thread.Dispose();

    private async Task LoadAsync()
    {
        try { await model.RefreshAsync(); }
        catch (Exception ex) { TicketsLog.For("Refresh").Error(ex, "The first load failed; the next change or poll tries again"); }
        if (stopped) return;
        watch = new DatabaseWatch(model.DbPath, TimeSpan.FromMilliseconds(settings.UiHostWatchSettleMs), TimeSpan.FromSeconds(settings.UiHostPollSeconds),
            () => thread.Post(() => _ = ApplyChangesAsync()));
        if (busConnected) watch.SetBusConnected(true);
    }

    private async Task ApplyChangesAsync()
    {
        if (stopped) return;
        try { await model.ApplyChangesAsync(); }
        catch (Exception ex) { TicketsLog.For("Refresh").Error(ex, "Applying ticket changes failed"); }
    }

    /// <summary>A burst of ticket events becomes one refresh, once it settles or has waited the longest it may.</summary>
    private void AttachBus()
    {
        busRefresh = new Timer(_ => thread.Post(() =>
        {
            busFirstPending = null;
            _ = ApplyChangesAsync();
        }));
        bus.TicketChanged += _ => thread.Post(() =>
        {
            var overdue = busFirstPending is { } first && DateTime.UtcNow - first >= busMaxWait;
            busFirstPending ??= DateTime.UtcNow;
            if (!overdue) SettleBus();
        });
        bus.ConnectionChanged += up => thread.Post(() =>
        {
            busConnected = up;
            watch?.SetBusConnected(up);
            if (up) SettleBus(); // catch up on what changed while it was down
            else model.ForgetEngineClis(); // stale once the stream drops; the next connect resends them
        });
        bus.LoginsChanged += l => thread.Post(() => model.ApplyEngineLogins(l));
        bus.ClisChanged += c => thread.Post(() => model.ApplyEngineClis(c));
        bus.AgentsChanged += a => thread.Post(() => model.ApplyEngineAgents(a));
        model.ShowWorkerOnBus = bus.TryShowWorker;
        bus.Start();
    }

    private void SettleBus()
    {
        if (!stopped) busRefresh?.Change(busSettle, Timeout.InfiniteTimeSpan);
    }
}
