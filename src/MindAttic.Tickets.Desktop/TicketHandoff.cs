using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace MindAttic.Tickets.Desktop;

/// <summary>
/// <c>--ticket ID</c> on the command line, and how a second start hands that id to the window already open: the first
/// instance listens on a named pipe (one per Windows session, like the single-instance mutex); a later start writes the
/// id to it and exits. The Orchestrator dashboard's ticket links (M.ORCH-T500) start Tickets Desktop this way.
/// </summary>
public static class TicketHandoff
{
    /// <summary>The pipe the window open in this Windows session listens on.</summary>
    public static string PipeName { get; } = $"MindAttic.Tickets.Desktop.{Process.GetCurrentProcess().SessionId}";

    /// <summary>How long a client has to send its id once connected.</summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The id after <c>--ticket</c> (or in <c>--ticket=ID</c>), trimmed and upper-cased; null when there isn't one.</summary>
    public static string? TicketArg(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string? value = null;
            if (a.Equals("--ticket", StringComparison.OrdinalIgnoreCase)) value = i + 1 < args.Count ? args[i + 1] : null;
            else if (a.StartsWith("--ticket=", StringComparison.OrdinalIgnoreCase)) value = a["--ticket=".Length..];
            if (value is null) continue;
            value = value.Trim();
            return value.Length == 0 || value.StartsWith("--", StringComparison.Ordinal) ? null : value.ToUpperInvariant();
        }
        return null;
    }

    /// <summary>What a handoff carries to open the Roadmap (M.TIX-T542): this, then the repo or ticket id, or nothing.</summary>
    public const string RoadmapPrefix = "ROADMAP:";

    /// <summary>
    /// The target after <c>--roadmap</c> (or in <c>--roadmap=TARGET</c>): a repo name or ticket id, trimmed; "" when
    /// <c>--roadmap</c> is given alone (open where it was left); null when there's no <c>--roadmap</c> or its target isn't a
    /// plain name (letters, digits, '.', '-', '_', at most 64).
    /// </summary>
    public static string? RoadmapArg(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string value;
            if (a.Equals("--roadmap", StringComparison.OrdinalIgnoreCase))
                value = i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : "";
            else if (a.StartsWith("--roadmap=", StringComparison.OrdinalIgnoreCase)) value = a["--roadmap=".Length..];
            else continue;
            value = value.Trim();
            return value.Length <= 64 && value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_') ? value : null;
        }
        return null;
    }

    /// <summary>A Roadmap target as (repo, ticket id): a ticket-shaped one (<c>CODE-T123</c>) is a ticket, anything else a repo,
    /// "" neither.</summary>
    public static (string? Repo, string? Id) RoadmapTarget(string target) =>
        target.Length == 0 ? (null, null)
        : System.Text.RegularExpressions.Regex.IsMatch(target, @"^[A-Z][A-Z0-9]*(\.[A-Z0-9]+)*-T\d+$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            ? (null, target.ToUpperInvariant()) : (target, null);

    /// <summary>Hands <paramref name="id"/> to the open window. False when nothing is listening within <paramref name="timeout"/>.</summary>
    public static bool Send(string id, TimeSpan timeout, string? pipeName = null)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.Out);
            pipe.Connect((int)timeout.TotalMilliseconds);
            var bytes = Encoding.UTF8.GetBytes(id);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Listens until <paramref name="stop"/> is cancelled, calling <paramref name="received"/> with each id a later start
    /// sends (on the thread pool: marshal to the UI thread yourself).
    /// </summary>
    public static async Task ListenAsync(Action<string> received, CancellationToken stop, string? pipeName = null)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(pipeName ?? PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                using var slow = CancellationTokenSource.CreateLinkedTokenSource(stop);
                slow.CancelAfter(ReadTimeout); // a client that connects and never writes mustn't block every later handoff
                string id;
                try { id = (await reader.ReadToEndAsync(slow.Token)).Trim(); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    TicketsLog.For("Handoff").Warning("A ticket handoff client sent nothing within {Seconds}s: dropped it", ReadTimeout.TotalSeconds);
                    continue;
                }
                if (id.Length > 0 && id.Length <= RoadmapPrefix.Length + 64) received(id.ToUpperInvariant());
            }
            catch (OperationCanceledException) { return; }
            catch (IOException ex)
            {
                TicketsLog.For("Handoff").Warning(ex, "A ticket handoff failed");
                try { await Task.Delay(500, stop); } catch (OperationCanceledException) { return; }
            }
            catch (Exception ex)
            {
                TicketsLog.For("Handoff").Error(ex, "A ticket handoff failed unexpectedly");
                try { await Task.Delay(500, stop); } catch (OperationCanceledException) { return; }
            }
        }
    }
}
