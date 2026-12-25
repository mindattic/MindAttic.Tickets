using System.Collections.Concurrent;
using MindAttic.Tickets.Desktop;
using MindAttic.Tickets.Desktop.Ui;

namespace MindAttic.Tickets.UiHost;

/// <summary>
/// The one thread the view models run on, as they do on a window's: work runs in the order it was posted, and an <c>await</c>
/// started here resumes here. A failure is logged and the thread carries on. Work posted after <see cref="Dispose"/> is dropped.
/// </summary>
public sealed class ModelThread : IUiDispatcher, IDisposable
{
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    private readonly BlockingCollection<Action> queue = [];
    private readonly Thread thread;

    public ModelThread()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "Tickets model" };
        thread.Start();
    }

    public void Post(Action action)
    {
        try { queue.Add(action); }
        catch (InvalidOperationException) { } // stopped
    }

    /// <summary>Runs <paramref name="work"/> on the model's thread; the task ends as it does.</summary>
    public Task RunAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async () =>
        {
            try { await work(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task;
    }

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new Context(this));
        foreach (var action in queue.GetConsumingEnumerable())
        {
            try { action(); }
            catch (Exception ex) { TicketsLog.For("Model").Error(ex, "Unhandled on the model thread"); }
        }
    }

    public void Dispose()
    {
        if (queue.IsAddingCompleted) return;
        queue.CompleteAdding();
        if (Thread.CurrentThread != thread) thread.Join(StopWait);
    }

    private sealed class Context(ModelThread owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => owner.Post(() => d(state));

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (Thread.CurrentThread == owner.thread) d(state);
            else owner.RunAsync(() => { d(state); return Task.CompletedTask; }).GetAwaiter().GetResult();
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
