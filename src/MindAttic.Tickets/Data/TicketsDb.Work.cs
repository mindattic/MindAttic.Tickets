using System.Globalization;
using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Data;

/// <summary>
/// A ticket's work attributes (M.TIX-T134): the member it's assigned to (by login email), the tokens reserved for it, and the
/// session working it now: the login it runs on and its session id, as the Orchestrator writes them while it runs the work.
/// </summary>
public sealed record TicketWork(string? Assignee, long Reserved, string? Login, string? Session, string? Since,
    string? Role = null, string? Subagent = null, string? Model = null)
{
    public static readonly TicketWork None = new(null, 0, null, null, null);

    /// <summary>Whether a session is working the ticket now.</summary>
    public bool IsWorking => Login is not null || Session is not null;

    internal bool IsEmpty => Assignee is null && Reserved == 0 && !IsWorking;

    /// <summary>
    /// Who's working it, as fully as it's known (M.TIX-T537): its role and subagent id, the model, and its session or
    /// login, each part included only when recorded - "implementer #3 (claude-sonnet-5-5) sess-abc" down to a bare
    /// login when nothing else was given. Null when nobody is working it.
    /// </summary>
    public string? Identity
    {
        get
        {
            if (!IsWorking) return null;
            var tag = Subagent is { Length: > 0 } s ? $"{Role ?? "agent"} #{s}" : Role;
            var parts = new[] { tag, Model is { Length: > 0 } m ? $"({m})" : null, Session ?? Login };
            return string.Join(' ', parts.Where(p => p is { Length: > 0 }));
        }
    }

    /// <summary>
    /// How its <c>working</c> history names it: the login first, then the rest of its <see cref="Identity"/> in parentheses
    /// ("agent@example.com (implementer #3 (claude-sonnet-5-5) sess-abc)"), so the activity feed's short "who"
    /// (<see cref="ActivityEvent.WorkerName"/>) stays the login; with no login (or nothing past it), just the <see cref="Identity"/>. Null when
    /// nobody is working it.
    /// </summary>
    public string? Described => Login is { } l && (this with { Login = null }).Identity is { } rest ? $"{l} ({rest})" : Identity;

    /// <summary>
    /// Whether this claim has gone quiet long enough (<see cref="TicketsDb.StaleAfter"/> since <see cref="Since"/>) that
    /// its session is presumed gone (M.TIX-T670): this repo has no way to ask the Orchestrator whether an arbitrary
    /// session is still alive, so age is the only signal it has of its own. False for a ticket nobody is working.
    /// </summary>
    public bool IsStale(DateTime nowUtc) =>
        IsWorking && Since is { } s
        && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var since)
        && nowUtc - since > TicketsDb.StaleAfter;
}

/// <summary>A change to a ticket's assignee: who had it before and who has it now (null: nobody).</summary>
public sealed record AssignChange(string TicketId, string? From, string? To)
{
    /// <summary>What it did, in words, by the members' emails.</summary>
    public string Text => (From, To) switch
    {
        (null, null) => $"{TicketId} wasn't assigned to anyone.",
        (null, { } to) => $"{TicketId} is assigned to {to}: it's dispatched only on that login.",
        ({ } from, null) => $"{TicketId} is no longer assigned to {from}: it's handed out like any unassigned ticket.",
        ({ } from, { } to) when from == to => $"{TicketId} was already assigned to {to}.",
        ({ } from, { } to) => $"{TicketId} is reassigned from {from} to {to}: it's dispatched only on {to}'s login.",
    };
}

public sealed partial class TicketsDb
{
    /// <summary>The most tokens that can be reserved: a quadrillion, far past any limit (the Orchestrator's own bound).</summary>
    public const long MaxReserved = 1_000_000_000_000_000;

    /// <summary>How long a claim can go without being renewed before <see cref="TicketWork.IsStale"/> presumes its session
    /// is gone (M.TIX-T670).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(12);

    /// <summary>A ticket's work attributes (none for a ticket never assigned, reserved or worked).</summary>
    public TicketWork Work(string id) =>
        Rows("SELECT assignee, reserved, login, session, since, role, subagent, model FROM ticket_work WHERE ticket_id = $id COLLATE NOCASE", r => ReadWork(r, 0), ("$id", CurrentId(id.Trim())))
            .DefaultIfEmpty(TicketWork.None).First();

    /// <summary>Every ticket's work attributes that has any, by ticket id (any case).</summary>
    public IReadOnlyDictionary<string, TicketWork> WorkStates() =>
        Rows("SELECT ticket_id, assignee, reserved, login, session, since, role, subagent, model FROM ticket_work", r => (r.GetString(0), ReadWork(r, 1)))
            .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every assigned ticket → its assignee's email.</summary>
    public IReadOnlyDictionary<string, string> Assignees() =>
        WorkStates().Where(kv => kv.Value.Assignee is not null).ToDictionary(kv => kv.Key, kv => kv.Value.Assignee!, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every ticket with tokens reserved → how many.</summary>
    public IReadOnlyDictionary<string, long> Reservations() =>
        WorkStates().Where(kv => kv.Value.Reserved > 0).ToDictionary(kv => kv.Key, kv => kv.Value.Reserved, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Assigns a ticket to the member signed in as <paramref name="email"/>, or reassigns it from whoever had it: the Orchestrator
    /// then dispatches it only on that login. Recorded in its history. Throws <see cref="ArgumentException"/> for an address that
    /// isn't one.
    /// </summary>
    public AssignChange Assign(string id, string email)
    {
        var to = NormalizeEmail(email) ?? throw new ArgumentException($"\"{email}\" isn't an email address.", nameof(email));
        return SetAssignee(id, to);
    }

    /// <summary>Takes a ticket off whoever it was assigned to.</summary>
    public AssignChange Unassign(string id) => SetAssignee(id, null);

    /// <summary>"Redelegate now": the assignment is dropped, so the ticket is handed on like an unassigned one (another member
    /// with room, else the API key).</summary>
    public AssignChange Redelegate(string id) => SetAssignee(id, null);

    private AssignChange SetAssignee(string id, string? to)
    {
        AssignChange change = null!;
        InWrite(() =>
        {
            var t = RequireTicket(id);
            var work = Work(t.Id);
            change = new AssignChange(t.Id, work.Assignee, to);
            if (work.Assignee == to) return;
            SaveWork(t.Id, work with { Assignee = to });
            Event(t.Id, "assignee", work.Assignee, to);
        });
        return change;
    }

    /// <summary>
    /// Sets aside <paramref name="tokens"/> uncached tokens for a ticket so background work can't spend them first; 0 releases the
    /// reservation, which works even for a ticket gone since. Recorded in its history.
    /// </summary>
    public void Reserve(string id, long tokens)
    {
        if (tokens is < 0 or > MaxReserved) throw new ArgumentOutOfRangeException(nameof(tokens), $"Reserve 0 to {MaxReserved} tokens.");
        InWrite(() =>
        {
            var key = tokens > 0 || Ticket(id) is not null ? RequireTicket(id).Id : id.Trim();
            var work = Work(key);
            if (work.Reserved == tokens) return;
            SaveWork(key, work with { Reserved = tokens });
            if (Ticket(key) is not null)
                Event(key, "reserved", work.Reserved.ToString(CultureInfo.InvariantCulture), tokens.ToString(CultureInfo.InvariantCulture));
        });
    }

    /// <summary>
    /// Records that a session is working the ticket now, on <paramref name="login"/> (its account email) and/or as
    /// <paramref name="session"/>: the Orchestrator writes it as it dispatches, and Tickets Desktop links back to it.
    /// <paramref name="role"/>, <paramref name="subagent"/> and <paramref name="model"/> (M.TIX-T537) name the claiming
    /// agent more fully still - its role, its subagent id within the session, and the model running it - so the record
    /// shows not just which login or session but which agent did the work; each kept as it was when omitted.
    /// </summary>
    public void SetWorking(string id, string? login, string? session, string? role = null, string? subagent = null, string? model = null)
    {
        var who = login is { Length: > 0 } ? NormalizeEmail(login) ?? throw new ArgumentException($"\"{login}\" isn't an email address.", nameof(login)) : null;
        var what = string.IsNullOrWhiteSpace(session) ? null : session.Trim();
        if (who is null && what is null) throw new ArgumentException("Say which login or session is working it.");
        string? OneLine(string? s) => string.IsNullOrWhiteSpace(s) ? null : string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        InWrite(() =>
        {
            var t = RequireTicket(id);
            var work = Work(t.Id);
            var next = work with { Login = who, Session = what, Role = OneLine(role) ?? work.Role, Subagent = OneLine(subagent) ?? work.Subagent, Model = OneLine(model) ?? work.Model, Since = Now() };
            if (work == next with { Since = work.Since }) return;
            // M.TIX-T670: this repo can't ask whether another claim's own session is still alive, so a successor claims
            // straight over it instead of needing 'orchestrator release' by hand first; either way (lapsed on its own
            // past StaleAfter, or handed off while still fresh), a note marks that the claim changed hands and why.
            if (work.IsWorking && (who != work.Login || what != work.Session))
                AddNote(t.Id, "system", work.IsStale(DateTime.UtcNow)
                    ? $"Claim lapsed: {work.Identity} hadn't renewed it since {work.Since}, so {next.Identity} took over {t.Id}."
                    : $"Claim handed off: {next.Identity} took over {t.Id} from {work.Identity} (claimed since {work.Since}).");
            SaveWork(t.Id, next);
            Event(t.Id, "working", work.Described, next.Described);
        });
    }

    /// <summary>Clears the session working the ticket (its work finished, or was released).</summary>
    public void ClearWorking(string id) => InWrite(() =>
    {
        var t = RequireTicket(id);
        var work = Work(t.Id);
        if (!work.IsWorking) return;
        SaveWork(t.Id, work with { Login = null, Session = null, Role = null, Subagent = null, Model = null, Since = null });
        Event(t.Id, "working", work.Described, null);
    });

    private void SaveWork(string id, TicketWork w)
    {
        if (w.IsEmpty)
        {
            Exec("DELETE FROM ticket_work WHERE ticket_id = $id", null, ("$id", id));
            return;
        }
        Exec(server is null
                ? "INSERT INTO ticket_work (ticket_id, assignee, reserved, login, session, since, role, subagent, model, updated) VALUES ($id, $a, $r, $l, $s, $since, $role, $sub, $mod, strftime('%Y-%m-%dT%H:%M:%SZ', 'now')) " +
                  "ON CONFLICT (ticket_id) DO UPDATE SET assignee = excluded.assignee, reserved = excluded.reserved, login = excluded.login, " +
                  "session = excluded.session, since = excluded.since, role = excluded.role, subagent = excluded.subagent, model = excluded.model, updated = excluded.updated"
                : "UPDATE ticket_work SET assignee = $a, reserved = $r, login = $l, session = $s, since = $since, role = $role, subagent = $sub, model = $mod, updated = strftime('%Y-%m-%dT%H:%M:%SZ', 'now') WHERE ticket_id = $id; " +
                  "IF @@ROWCOUNT = 0 INSERT INTO ticket_work (ticket_id, assignee, reserved, login, session, since, role, subagent, model, updated) VALUES ($id, $a, $r, $l, $s, $since, $role, $sub, $mod, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))",
            null, ("$id", id), ("$a", w.Assignee), ("$r", w.Reserved), ("$l", w.Login), ("$s", w.Session), ("$since", w.Since),
            ("$role", w.Role), ("$sub", w.Subagent), ("$mod", w.Model));
    }

    private static TicketWork ReadWork(System.Data.Common.DbDataReader r, int at) => new(
        r.IsDBNull(at) ? null : r.GetString(at), Convert.ToInt64(r.GetValue(at + 1), CultureInfo.InvariantCulture),
        r.IsDBNull(at + 2) ? null : r.GetString(at + 2), r.IsDBNull(at + 3) ? null : r.GetString(at + 3), r.IsDBNull(at + 4) ? null : r.GetString(at + 4),
        r.IsDBNull(at + 5) ? null : r.GetString(at + 5), r.IsDBNull(at + 6) ? null : r.GetString(at + 6), r.IsDBNull(at + 7) ? null : r.GetString(at + 7));

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>An email address trimmed and lower-cased, or null when <paramref name="email"/> isn't one.</summary>
    public static string? NormalizeEmail(string? email) =>
        email?.Trim() is { Length: > 0 } e && Email().IsMatch(e) ? e.ToLowerInvariant() : null;

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex Email();

    // ── Blocking ────────────────────────────────────────────────────────────

    /// <summary>
    /// Makes <paramref name="id"/> wait for <paramref name="by"/> (each a <c>requires</c> link); <paramref name="clear"/> first drops
    /// what it required, so with <paramref name="by"/> it replaces them. Everything is checked before anything changes (each
    /// ticket exists, none is itself, none would close a cycle), and it's one transaction. Returns what it requires now.
    /// </summary>
    public IReadOnlyList<string> Block(string id, IEnumerable<string> by, bool clear = false)
    {
        var wanted = by.Select(b => b.Trim()).Where(b => b.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        IReadOnlyList<string> now = [];
        InWrite(() =>
        {
            var t = RequireTicket(id);
            var missing = wanted.Where(b => Ticket(b) is null).ToList();
            if (missing.Count > 0) throw new KeyNotFoundException($"There's no ticket {string.Join(", ", missing)}. Nothing changed.");
            var targets = wanted.Select(b => RequireTicket(b).Id).ToList();
            if (targets.Contains(t.Id, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException($"{t.Id} can't require itself. Nothing changed.");
            foreach (var b in targets)
                if (Requires(b, transitive: true).Contains(t.Id, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{b} already (indirectly) requires {t.Id}; that would be a cycle. Nothing changed.");
            if (clear)
                foreach (var to in Requires(t.Id)) RemoveLink(t.Id, to, "requires");
            foreach (var b in targets) AddLinkCore(t.Id, b, "requires", "blocked by hand");
            now = Requires(t.Id);
        });
        return now;
    }
}
