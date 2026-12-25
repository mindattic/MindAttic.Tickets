using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using MindAttic.Tickets.Desktop.Ui;
using MindAttic.Tickets.Desktop.Bus;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>One line of the Activity feed: a change to a ticket, when, and (for a close) who was working it. The newest line of a
/// ticket being worked now also names the CLI working it, from the engine (<see cref="Cli"/>, M.TIX-T1042).</summary>
public sealed class ActivityRowViewModel(ActivityEvent e) : ObservableObject
{
    private string? cli;

    public ActivityEvent Event { get; } = e;
    public long Seq => Event.Seq;
    public string TicketId => Event.TicketId;
    public string Repo => Event.Repo;
    public string Summary => Event.Summary;
    public string When { get; } = MainViewModel.LocalTime(e.At);
    public bool IsClose => Event.IsClose;

    /// <summary>What happened, and by whom when an agent was working it.</summary>
    public string Change { get; } = e.IsClose && e.WorkerName is { } who ? $"{e.Text} by {who}" : e.Text;

    /// <summary>The CLI working the ticket now, as the engine's <c>logins</c> and <c>clis</c> say: its login, machine, window
    /// and state ("CLI: Ryan on DESKTOP-1 · window shown · busy"), or that it isn't known. Null when nobody works it.</summary>
    public string? Cli
    {
        get => cli;
        set { if (Set(ref cli, value)) { Raise(nameof(Text)); Raise(nameof(SpokenName)); } }
    }

    /// <summary>The change, with the CLI working the ticket on a second line while it's worked.</summary>
    public string Text => Cli is { } c ? $"{Change}\n{c}" : Change;

    /// <summary>The whole line as a screen reader says it (the row style's automation name).</summary>
    public string SpokenName => $"{When}, {TicketId} in {Repo}: {Change}. {(Cli is { } c ? c + ". " : "")}{Summary}";
}

/// <summary>A toast: an agent closed a ticket (M.TIX-T84). Clicking it opens the ticket; it goes by itself after a few seconds.</summary>
public sealed record ActivityToast(string TicketId, string Title, string Body)
{
    public string Spoken => $"{Title}. {Body}";
}

/// <summary>
/// The Activity view (M.TIX-T84): every ticket change across the workspace's repos as it happens, newest first, read from the
/// ticket database's history (<c>ticket_events</c>) with every refresh, so agents' changes show within seconds. When a ticket an
/// agent was working is closed, a toast says so (and a screen reader hears it); changes this window made itself don't toast.
/// </summary>
public sealed partial class MainViewModel
{
    public const string ActivityView = "Activity";

    /// <summary>How many changes the feed keeps, newest first.</summary>
    public const int ActivityLimit = 300;

    /// <summary>How many toasts show at once; the oldest goes first.</summary>
    public const int MaxToasts = 4;

    private readonly List<ActivityEvent> activity = [];
    private readonly HashSet<string> ownCloses = new(StringComparer.OrdinalIgnoreCase);
    private long lastActivitySeq;
    private bool activityLoaded;
    private ActivityRowViewModel? selectedActivityRow;
    private ICommand? openToastCommand, dismissToastCommand;

    public bool IsActivityView => SelectedView == ActivityView;

    public ObservableCollection<ActivityRowViewModel> ActivityRows { get; } = [];

    /// <summary>Toasts showing now, oldest first. The window removes each after <see cref="ToastLifetime"/>.</summary>
    public ObservableCollection<ActivityToast> Toasts { get; } = [];

    public static readonly TimeSpan ToastLifetime = TimeSpan.FromSeconds(10);

    public ActivityRowViewModel? SelectedActivityRow
    {
        get => selectedActivityRow;
        set { if (Set(ref selectedActivityRow, value) && value is not null) _ = ShowDetailAsync(value.TicketId); }
    }

    /// <summary>Opens a toast's ticket in the detail pane and dismisses it.</summary>
    public ICommand OpenToastCommand => openToastCommand ??= new RelayCommand(async p =>
    {
        if (p is not ActivityToast t) return;
        DismissToast(t);
        await ShowDetailAsync(t.TicketId);
    }, p => p is ActivityToast);

    public ICommand DismissToastCommand => dismissToastCommand ??= new RelayCommand(p => DismissToast(p as ActivityToast), p => p is ActivityToast);

    public void DismissToast(ActivityToast? toast)
    {
        if (toast is not null) Toasts.Remove(toast);
    }

    /// <summary>Reads what changed since the last read. The first read fills the feed and toasts nothing (it's history).</summary>
    private async Task RefreshActivityAsync()
    {
        IReadOnlyList<ActivityEvent> fresh;
        try
        {
            var after = lastActivitySeq;
            fresh = await Task.Run(() => store.Activity(after, activityLoaded ? int.MaxValue : ActivityLimit));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException)
        {
            TicketsLog.For("Activity").Warning(ex, "Couldn't read the activity feed from {Db}", store.DbPath);
            return;
        }
        // Refreshes overlap (the watcher, the poll, an action): only take what no earlier one already took.
        var added = fresh.Where(e => e.Seq > lastActivitySeq).OrderBy(e => e.Seq).ToList();
        var first = !activityLoaded;
        activityLoaded = true;
        if (added.Count == 0) return;
        lastActivitySeq = added[^1].Seq;
        activity.InsertRange(0, added.AsEnumerable().Reverse());
        if (activity.Count > ActivityLimit) activity.RemoveRange(ActivityLimit, activity.Count - ActivityLimit);
        if (!first)
            foreach (var e in added.Where(e => e.IsClose))
                if (!ownCloses.Remove(e.TicketId) && IsAgent(e.Worker)) Toast(e);
        ApplyActivity();
        if (IsActivityView) StatusMessage = ActivityStatus;
    }

    /// <summary>An agent, not a hand: a session recorded as working it that isn't the Board's "worked by hand" marker.</summary>
    private static bool IsAgent(string? worker) =>
        worker is { Length: > 0 } && !worker.Contains(Board.HandSession, StringComparison.OrdinalIgnoreCase);

    private void Toast(ActivityEvent e)
    {
        var verb = e.New == TicketRules.WontDo ? "closed as wont-do" : "closed";
        var toast = new ActivityToast(e.TicketId, $"{e.WorkerName} {verb} {e.TicketId}", $"{e.Repo}: {e.Summary}");
        while (Toasts.Count >= MaxToasts) Toasts.RemoveAt(0);
        Toasts.Add(toast);
        Announcement = toast.Spoken;
    }

    /// <summary>The feed as the repo filter and search narrow it.</summary>
    private void ApplyActivity()
    {
        bool Match(ActivityEvent e) =>
            (RepoFilter == AllRepos || e.Repo.Equals(RepoFilter, StringComparison.OrdinalIgnoreCase)) &&
            (Search.Length == 0 || e.TicketId.Contains(Search, StringComparison.OrdinalIgnoreCase) ||
             e.Summary.Contains(Search, StringComparison.OrdinalIgnoreCase) || e.Repo.Contains(Search, StringComparison.OrdinalIgnoreCase) ||
             e.Text.Contains(Search, StringComparison.OrdinalIgnoreCase) || (e.Worker?.Contains(Search, StringComparison.OrdinalIgnoreCase) ?? false));
        ActivityRows.SyncBy(activity.Where(Match), e => e.Seq, r => r.Seq, e => new ActivityRowViewModel(e), (_, _) => { });
        if (selectedActivityRow is { } sel && !ActivityRows.Contains(sel)) selectedActivityRow = null;
        ApplyCliLines();
    }

    // ── The engine's logins and CLIs (M.TIX-T1042) ──
    // The engine (the Orchestrator daemon) publishes every login (logins, M.ORCH-T4978) and every running CLI (clis,
    // M.ORCH-T4979) on the app bus; the Activity view names the CLI working each ticket from them rather than reading
    // .claude-accounts or the TermHost registry itself. A claim records the agent's session id and clis the hosted one, so the
    // engine's figures, which name each agent session's process, join them. Without the engine the line says it isn't known.

    private readonly Dictionary<string, BusLogin> engineLogins = new(StringComparer.OrdinalIgnoreCase);
    private CliList? engineClis;
    private Dictionary<string, int> engineCliPids = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes the engine's latest login list (it replaces the last).</summary>
    public void ApplyEngineLogins(LoginsPayload payload)
    {
        engineLogins.Clear();
        foreach (var l in payload.Logins ?? [])
            if (l is { Email.Length: > 0 }) engineLogins[l.Email] = l;
        ApplyCliLines();
    }

    /// <summary>Takes the engine's latest CLI list (it replaces the last; a CLI missing from it has ended).</summary>
    public void ApplyEngineClis(CliList payload)
    {
        engineClis = payload;
        ApplyCliLines();
    }

    /// <summary>Takes which CLI process runs each agent session (it replaces the last). It comes every few seconds, mostly the same.</summary>
    public void ApplyEngineAgents(AgentSessions payload)
    {
        var pids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in payload.Agents ?? [])
            if (a is { SessionId.Length: > 0, CliPid: { } pid }) pids[a.SessionId] = pid;
        if (pids.Count == engineCliPids.Count && pids.All(p => engineCliPids.TryGetValue(p.Key, out var had) && had == p.Value)) return;
        engineCliPids = pids;
        ApplyCliLines();
    }

    /// <summary>Forgets the engine's lists (its stream dropped): the rows say the CLI isn't known until it's back.</summary>
    public void ForgetEngineClis()
    {
        engineLogins.Clear();
        engineClis = null;
        engineCliPids.Clear();
        ApplyCliLines();
    }

    /// <summary>Names the CLI working each ticket on that ticket's newest row (the feed is newest first); every other row none.</summary>
    private void ApplyCliLines()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in ActivityRows)
            row.Cli = seen.Add(row.TicketId) && !row.IsClose ? CliLine(row.TicketId) : null;
    }

    /// <summary>"CLI: Ryan on DESKTOP-1 · window shown · busy" for the CLI the engine says works <paramref name="id"/>; null when
    /// nobody works the ticket now. What the engine doesn't say is called not known: a CLI is never picked by its login or repo,
    /// since one login runs several and a CLI at the workspace root works other repos' tickets.</summary>
    private string? CliLine(string id)
    {
        if (WorkingNow(id) is not { } who) return null;
        if (engineClis is not { } list) return "CLI: not known, the engine isn't listing its CLIs";
        var machine = list.Machine is { Length: > 0 } m ? m : "a machine it doesn't name";
        if (CliOf(who.Session, list.Clis ?? []) is not { } cli)
            return $"CLI: {(who.Login is { Length: > 0 } claimed ? LoginName(claimed) : "login not known")} · the engine on {machine} doesn't say which CLI";
        var parts = new List<string> { $"CLI: {LoginName(cli.Login)} on {machine}", cli.Window ? "window shown" : "window hidden" };
        if (cli.State is { Length: > 0 } state) parts.Add(state);
        if (cli.Login is { Length: > 0 } login && engineLogins.TryGetValue(login, out var l) && l.Locked) parts.Add("login locked");
        return string.Join(" · ", parts);
    }

    /// <summary>The CLI running <paramref name="session"/>: the one with that hosted session id, else the one whose process the
    /// engine says runs that agent session. Null when it doesn't say.</summary>
    private BusCli? CliOf(string? session, IReadOnlyList<BusCli> clis) =>
        session is not { Length: > 0 } ? null
        : clis.FirstOrDefault(c => session.Equals(c.Session, StringComparison.OrdinalIgnoreCase))
          ?? (engineCliPids.TryGetValue(session, out var pid) ? clis.FirstOrDefault(c => c.Pid == pid) : null);

    /// <summary>The login's name as the engine shows it, else its email; the global login when there's none.</summary>
    private string LoginName(string? login) =>
        login is not { Length: > 0 } ? "the global login"
        : engineLogins.TryGetValue(login, out var l) && l.DisplayName is { Length: > 0 } d ? d : login;

    /// <summary>Who works <paramref name="id"/> now: the Orchestrator's live worker, else the ticket's latest <c>working</c>
    /// change in the feed ("login (session)", a login, or a session); null when nobody does.</summary>
    private (string? Login, string? Session)? WorkingNow(string id)
    {
        var worker = WorkerOf(id) is { Orphaned: false } w ? w : null;
        if (worker is { Session.Length: > 0 }) return (worker.Login, worker.Session);
        var last = activity.FirstOrDefault(e => e.Field == "working" && e.TicketId.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (last?.New is not { Length: > 0 } n) return worker is { Login.Length: > 0 } ? (worker.Login, null) : null;
        var i = n.IndexOf(" (", StringComparison.Ordinal);
        if (i > 0) return (n[..i], n[(i + 2)..].TrimEnd(')'));
        return n.Contains('@') ? (n, null) : (null, n);
    }

    private string ActivityStatus => $"Activity: {ActivityRows.Count} of the {activity.Count} most recent changes shown.";

    internal static string LocalTime(string at) =>
        DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : at;
}
