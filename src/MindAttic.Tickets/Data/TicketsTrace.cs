using System.Collections.Concurrent;
using System.Diagnostics;

namespace MindAttic.Tickets.Data;

/// <summary>
/// With <see cref="EnvVar"/> set, every SQL Server round trip (open, command) and every SQLite-copy step is written to
/// stderr with its elapsed milliseconds, so a slow command over a long link shows where its time goes (M.TIX-T734).
/// </summary>
public static class TicketsTrace
{
    public const string EnvVar = "MINDATTIC_TICKETS_TRACE";

    public static readonly bool On = Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 } v && v != "0";

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly ConcurrentDictionary<Guid, long> Started = new();
    private static int subscribed;
    private static int commands;

    /// <summary>Subscribes to SqlClient's diagnostics once, when tracing is on.</summary>
    internal static void Listen()
    {
        if (!On || Interlocked.Exchange(ref subscribed, 1) == 1) return;
        DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(l =>
        {
            if (l.Name == "SqlClientDiagnosticListener") l.Subscribe(new Observer<KeyValuePair<string, object?>>(OnEvent));
        }));
    }

    private static void OnEvent(KeyValuePair<string, object?> e)
    {
        var id = e.Value?.GetType().GetProperty("OperationId")?.GetValue(e.Value) is Guid g ? g : Guid.Empty;
        if (e.Key.EndsWith("Before", StringComparison.Ordinal)) { Started[id] = Clock.ElapsedTicks; return; }
        if (!Started.TryRemove(id, out var start)) return;
        var ms = (Clock.ElapsedTicks - start) * 1000.0 / Stopwatch.Frequency;
        if (e.Key.Contains("Command", StringComparison.Ordinal))
        {
            var text = (e.Value?.GetType().GetProperty("Command")?.GetValue(e.Value) as System.Data.Common.DbCommand)?.CommandText ?? "";
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            Write($"sql #{Interlocked.Increment(ref commands)} {ms,7:0.0} ms  {(text.Length > 110 ? text[..110] + "..." : text)}");
        }
        else if (e.Key.Contains("Open", StringComparison.Ordinal)) Write($"open     {ms,7:0.0} ms");
    }

    /// <summary>Times <paramref name="step"/> when tracing is on.</summary>
    internal static T Time<T>(string step, Func<T> run)
    {
        if (!On) return run();
        var start = Clock.ElapsedTicks;
        try { return run(); }
        finally { Write($"step     {(Clock.ElapsedTicks - start) * 1000.0 / Stopwatch.Frequency,7:0.0} ms  {step}"); }
    }

    internal static void Time(string step, Action run) => Time(step, () => { run(); return 0; });

    public static void Write(string line)
    {
        if (On) Console.Error.WriteLine($"[trace {Clock.Elapsed.TotalMilliseconds,8:0} ms] {line}");
    }

    private sealed class Observer<T>(Action<T> next) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => next(value);
    }
}
