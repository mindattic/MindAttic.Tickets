using System.Data.Common;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Data;

/// <summary>An open ticket's place in the work queue: whether it's approved for work, its priority (higher runs sooner), and
/// its effort estimate in tokens (M.TIX-T75; null while it has none), which orders tickets of one priority smallest first, and its
/// friendly name (M.TIX-T313; null while it has none), and its graph weight (M.TIX-T316), which orders tickets of one priority
/// heaviest first.</summary>
public sealed record QueueEntry(string Repo, Ticket Ticket, string Approval, long Priority, long? Estimate = null, string? Name = null, GraphWeight? Weight = null, string? Scope = null)
{
    /// <summary>"ID · name" (or the summary cut short when it has no name): how lists and the Orchestrator's header name it.</summary>
    public string Caption => TicketsDb.Caption(Ticket.Id, Name, Ticket.Summary);
}

public sealed partial class TicketsDb
{
    public const string Proposed = "proposed";
    public const string Approved = "approved";
    public const string Rejected = "rejected";

    public static readonly IReadOnlyList<string> Approvals = [Proposed, Approved, Rejected];

    /// <summary>
    /// Open tickets (optionally for one repo) with approval, priority, estimate and graph weight: highest priority first (the
    /// author's word always wins), then heaviest graph weight (M.TIX-T316: what most other open work, across the most repos,
    /// waits on), then smallest estimate (M.TIX-T75; those without one after those with), then oldest. Weights are worked out
    /// from the whole graph on every call, so a link or close moves the order at once (no cached weight to go stale).
    /// With <paramref name="agent"/>, a ticket bound to a different agent (M.TIX-T625, <see cref="SetScope"/>) is left out:
    /// the queue and allocation never hand a CLI anything outside its own scope. Without it, every open ticket shows,
    /// scoped or not (the whole-workspace view, e.g. Tickets Desktop's Queue tab).
    /// </summary>
    public IReadOnlyList<QueueEntry> Queue(string? repo = null, string? agent = null)
    {
        var weights = GraphWeights();
        var rows = QueueRows(repo)
            .Where(q => agent is null || q.Scope is null || string.Equals(q.Scope, agent, StringComparison.OrdinalIgnoreCase))
            .Select(q => q with { Weight = weights.GetValueOrDefault(q.Ticket.Id) ?? GraphWeight.None(q.Ticket.Id) });
        return GraphWeight.Order(rows, q => q.Priority, q => q.Weight!.Value);
    }

    /// <summary>Every open ticket's graph weight (M.TIX-T316), by ID (any case): what the Orchestrator orders its dispatch by,
    /// after explicit priority.</summary>
    public IReadOnlyDictionary<string, GraphWeight> GraphWeights() => GraphWeight.Of(Graph());

    private IReadOnlyList<QueueEntry> QueueRows(string? repo) =>
        [.. Rows(
            "SELECT t.repo, t.id, t.date, t.type, t.status, t.summary, t.ref, COALESCE(q.approval, 'proposed'), COALESCE(q.priority, 0), q.estimate, n.name, s.agent " +
            // Without case, as ticket_queue.ticket_id's own collation compares: said here so SQL Server joins it the same way.
            "FROM tickets t LEFT JOIN ticket_queue q ON q.ticket_id = t.id COLLATE NOCASE LEFT JOIN ticket_names n ON n.ticket_id = t.id COLLATE NOCASE " +
            "LEFT JOIN ticket_scope s ON s.ticket_id = t.id COLLATE NOCASE " +
            "WHERE t.status = 'open' AND ($r IS NULL OR t.repo = $r COLLATE NOCASE) " +
            "ORDER BY COALESCE(q.priority, 0) DESC, CASE WHEN q.estimate IS NULL THEN 1 ELSE 0 END, q.estimate, t.date, t.repo COLLATE NOCASE, t.ordinal",
            r => new QueueEntry(r.GetString(0), ReadTicket(r, 1), r.GetString(7), r.GetInt64(8), r.IsDBNull(9) ? null : r.GetInt64(9), r.IsDBNull(10) ? null : r.GetString(10),
                Scope: r.IsDBNull(11) ? null : r.GetString(11)),
            ("$r", repo))];


    /// <summary>The largest estimate a ticket takes (a quadrillion tokens; past it is a typo), as a reservation.</summary>
    public const long MaxEstimate = MaxReserved;

    /// <summary>A ticket's effort estimate in tokens (M.TIX-T75), or null while it has none.</summary>
    public long? Estimate(string id) =>
        Rows("SELECT estimate FROM ticket_queue WHERE ticket_id = $id", r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0), ("$id", id)).FirstOrDefault();

    /// <summary>Every ticket's estimate that has one.</summary>
    public IReadOnlyDictionary<string, long> Estimates() =>
        Rows("SELECT ticket_id, estimate FROM ticket_queue WHERE estimate IS NOT NULL", r => (r.GetString(0), r.GetInt64(1)))
            .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>Sets a ticket's effort estimate in tokens (null clears it), recorded in its history.</summary>
    public void SetEstimate(string id, long? tokens)
    {
        if (tokens is < 0 or > MaxEstimate) throw new ArgumentOutOfRangeException(nameof(tokens), $"Estimate 0 to {MaxEstimate} tokens.");
        InWrite(() => SetEstimateCore(RequireTicket(id).Id, tokens));
    }

    /// <summary>
    /// Gives each open ticket (optionally one repo's) with no estimate the median of what finished tickets like it cost
    /// (<paramref name="costs"/>, the Orchestrator's TicketCosts; see <see cref="EstimateSeed"/>), in one transaction; with
    /// <paramref name="overwrite"/>, those that have one get it again too. Returns what each was given; with
    /// <paramref name="dryRun"/>, what each would be given, nothing written.
    /// </summary>
    public IReadOnlyList<SeededEstimate> SeedEstimates(IReadOnlyList<PastCost> costs, string? repo = null, bool overwrite = false, bool dryRun = false)
    {
        var seed = new EstimateSeed(costs);
        var had = Estimates();
        var given = new List<SeededEstimate>();
        foreach (var q in QueueRows(repo))
        {
            if (!overwrite && had.ContainsKey(q.Ticket.Id)) continue;
            if (seed.Estimate(q.Repo, q.Ticket.Type, q.Ticket.Id) is not { } e) continue;
            if (had.TryGetValue(q.Ticket.Id, out var now) && now == e.Tokens) continue;
            given.Add(new SeededEstimate(q.Repo, q.Ticket.Id, e));
        }
        if (!dryRun && given.Count > 0)
            InWrite(() => { foreach (var g in given) SetEstimateCore(g.TicketId, g.Estimate.Tokens); });
        return given;
    }

    private void SetEstimateCore(string id, long? tokens)
    {
        var old = Estimate(id);
        if (old == tokens) return;
        var (approval, priority) = QueueState(id);
        Exec(server is null
                ? "INSERT INTO ticket_queue (ticket_id, approval, priority, updated, estimate) VALUES ($id, $a, $p, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), $e) " +
                  "ON CONFLICT (ticket_id) DO UPDATE SET estimate = excluded.estimate, updated = excluded.updated"
                : "UPDATE ticket_queue SET estimate = $e, updated = strftime('%Y-%m-%dT%H:%M:%SZ', 'now') WHERE ticket_id = $id; " +
                  "IF @@ROWCOUNT = 0 INSERT INTO ticket_queue (ticket_id, approval, priority, updated, estimate) VALUES ($id, $a, $p, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), $e)",
            null, ("$id", id), ("$a", approval), ("$p", priority), ("$e", tokens));
        Event(id, "estimate", old?.ToString(System.Globalization.CultureInfo.InvariantCulture), tokens?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Approval and priority for any ticket, open or not (a ticket never queued is proposed at 0).</summary>
    public (string Approval, long Priority) QueueState(string id) =>
        Rows("SELECT approval, priority FROM ticket_queue WHERE ticket_id = $id", r => (r.GetString(0), r.GetInt64(1)), ("$id", id))
            .DefaultIfEmpty((Proposed, 0L)).First();

    /// <summary>Approves a ticket for work; closed and wont-do tickets can be approved too (M.TIX-T679): approval
    /// tracks whether the work was sanctioned, not whether the ticket is still open.</summary>
    public void Approve(string id) => InWrite(() => SetApprovalCore(RequireTicket(id).Id, Approved));

    /// <summary>Approves a ticket and, with <paramref name="cascade"/>, every open ticket part-of it at any depth
    /// (M.TIX-T388), in one transaction; returns the IDs approved, the ticket itself first. Closed and wont-do
    /// tickets can be approved too (M.TIX-T679).</summary>
    public IReadOnlyList<string> Approve(string id, bool cascade) => SetApproval(RequireTicket(id).Id, Approved, cascade);

    /// <summary>Puts a ticket back to proposed and, with <paramref name="cascade"/>, every open ticket part-of it at any depth
    /// (M.TIX-T388); returns the IDs changed, the ticket itself first.</summary>
    public IReadOnlyList<string> Unapprove(string id, bool cascade) => SetApproval(RequireTicket(id).Id, Proposed, cascade);

    private IReadOnlyList<string> SetApproval(string root, string approval, bool cascade)
    {
        IReadOnlyList<string> ids = cascade ? [root, .. Graph().Descendants(root).Where(n => n.IsOpen).Select(n => n.Id)] : [root];
        InWrite(() => { foreach (var x in ids) SetApprovalCore(x, approval); });
        return ids;
    }

    /// <summary>Puts a ticket back to proposed (neither approved nor rejected).</summary>
    public void Unapprove(string id) => InWrite(() => SetApprovalCore(RequireTicket(id).Id, Proposed));

    /// <summary>Rejects an open ticket: approval becomes rejected and it closes as wont-do with <paramref name="reason"/> as its ref.
    /// With a <paramref name="fence"/>, refused as <see cref="CloseTree"/> refuses a close of a ticket held by another
    /// machine or CLI, roll-ups included (M.TIX-T738).</summary>
    public Ticket Reject(string id, string reason, MeshFence? fence = null)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A rejection needs a reason.", nameof(reason));
        Ticket closed = null!;
        InWrite(() =>
        {
            var t = RequireOpen(id);
            SetApprovalCore(t.Id, Rejected);
            closed = t with { Status = TicketRules.WontDo, Ref = reason.Trim() };
            Exec("UPDATE tickets SET status = $s, ref = $ref WHERE id = $id", null, ("$s", closed.Status), ("$ref", closed.Ref), ("$id", t.Id));
            var rolled = new List<Ticket>();
            RollUp(t.Id, rolled, []); // a rejected last child finishes its parent too (M.TIX-T364)
            CheckMeshClaims(t.Id, [t.Id, .. rolled.Select(r => r.Id)], fence);
        });
        return closed;
    }

    /// <summary>Sets one ticket's priority (higher runs sooner).</summary>
    public void SetPriority(string id, long priority) => InWrite(() => SetPriorityCore(RequireTicket(id).Id, priority));

    /// <summary>Sets <paramref name="id"/>'s priority and, with <paramref name="cascade"/>, every open ticket part-of it at any depth
    /// (M.TIX-T387), in one transaction; returns the IDs set, the ticket itself first.</summary>
    public IReadOnlyList<string> SetPriority(string id, long priority, bool cascade)
    {
        var root = RequireTicket(id).Id;
        IReadOnlyList<string> ids = cascade ? [root, .. Graph().Descendants(root).Where(n => n.IsOpen).Select(n => n.Id)] : [root];
        InWrite(() => { foreach (var x in ids) SetPriorityCore(x, priority); });
        return ids;
    }

    /// <summary>Moves a ticket's priority by <paramref name="by"/> (negative lowers it), read and written in one transaction;
    /// returns the new priority.</summary>
    public long Bump(string id, long by)
    {
        long next = 0;
        InWrite(() =>
        {
            var t = RequireTicket(id);
            next = QueueState(t.Id).Priority + by;
            SetPriorityCore(t.Id, next);
        });
        return next;
    }

    /// <summary>
    /// Orders <paramref name="idsInOrder"/> first-to-last by giving them descending priorities (n … 1), in one transaction;
    /// tickets left out keep theirs. Only tickets whose priority actually changes are written and recorded.
    /// </summary>
    public void Reorder(IReadOnlyList<string> idsInOrder)
    {
        if (idsInOrder.Distinct(StringComparer.OrdinalIgnoreCase).Count() != idsInOrder.Count)
            throw new ArgumentException("Each ticket may appear only once.", nameof(idsInOrder));
        InWrite(() =>
        {
            for (var i = 0; i < idsInOrder.Count; i++)
                SetPriorityCore(RequireTicket(idsInOrder[i]).Id, idsInOrder.Count - i);
        });
    }

    /// <summary>
    /// Moves <paramref name="id"/> to its place in <paramref name="newOrder"/> (a list as shown, already rearranged) by
    /// writing as few priorities as it can: the ticket goes one above its new lower neighbour (or below its upper one),
    /// then only the neighbours that would tie or invert are nudged, up the list or down it, whichever touches fewer.
    /// Tickets not in the list, and the rest of it, keep their priority, so one drag doesn't hand everything a manual rank.
    /// </summary>
    public void Move(string id, IReadOnlyList<string> newOrder)
    {
        var at = newOrder.ToList().FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (at < 0) throw new ArgumentException($"{id} isn't in the new order.", nameof(newOrder));
        InWrite(() =>
        {
            var ids = newOrder.Select(x => RequireTicket(x).Id).ToList();
            var p = ids.Select(x => QueueState(x).Priority).ToList();
            var up = Placement(p, at, upward: true);
            var down = Placement(p, at, upward: false);
            foreach (var (index, priority) in up.Count <= down.Count ? up : down)
                SetPriorityCore(ids[index], priority);
        });
    }

    /// <summary>The priorities to write (index → value) so item <paramref name="at"/> sits strictly between its neighbours.</summary>
    private static List<(int Index, long Priority)> Placement(List<long> p, int at, bool upward)
    {
        var writes = new List<(int, long)>();
        long mine;
        if (upward)
        {
            mine = at + 1 < p.Count ? p[at + 1] + 1 : at > 0 ? p[at - 1] - 1 : p[at];
            writes.Add((at, mine));
            var needed = mine + 1;
            for (var j = at - 1; j >= 0 && p[j] < needed; j--, needed++) writes.Add((j, needed));
        }
        else
        {
            mine = at > 0 ? p[at - 1] - 1 : at + 1 < p.Count ? p[at + 1] + 1 : p[at];
            writes.Add((at, mine));
            var needed = mine - 1;
            for (var j = at + 1; j < p.Count && p[j] > needed; j++, needed--) writes.Add((j, needed));
        }
        return [.. writes.Where(w => p[w.Item1] != w.Item2)];
    }

    /// <summary>Approval and priority of every ticket that has any (others are proposed at 0).</summary>
    public IReadOnlyDictionary<string, (string Approval, long Priority)> QueueStates() =>
        Rows("SELECT ticket_id, approval, priority FROM ticket_queue", r => (r.GetString(0), r.GetString(1), r.GetInt64(2)))
            .ToDictionary(x => x.Item1, x => (x.Item2, x.Item3), StringComparer.OrdinalIgnoreCase);

    private void SetApprovalCore(string id, string approval)
    {
        var (old, priority) = QueueState(id);
        if (old == approval) return;
        Upsert(id, approval, priority);
        Event(id, "approval", old, approval);
    }

    private void SetPriorityCore(string id, long priority)
    {
        var (approval, old) = QueueState(id);
        if (old == priority) return;
        Upsert(id, approval, priority);
        Event(id, "priority", old.ToString(System.Globalization.CultureInfo.InvariantCulture), priority.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void Upsert(string id, string approval, long priority) =>
        Exec(server is null
                ? "INSERT INTO ticket_queue (ticket_id, approval, priority, updated) VALUES ($id, $a, $p, strftime('%Y-%m-%dT%H:%M:%SZ', 'now')) " +
                  "ON CONFLICT (ticket_id) DO UPDATE SET approval = excluded.approval, priority = excluded.priority, updated = excluded.updated"
                // ticket_id is case-insensitive there as here (its column's collation), so the update finds the row the insert would clash with.
                : "UPDATE ticket_queue SET approval = $a, priority = $p, updated = strftime('%Y-%m-%dT%H:%M:%SZ', 'now') WHERE ticket_id = $id; " +
                  "IF @@ROWCOUNT = 0 INSERT INTO ticket_queue (ticket_id, approval, priority, updated) VALUES ($id, $a, $p, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))",
            null, ("$id", id), ("$a", approval), ("$p", priority));

    private void Event(string id, string field, string? old, string? value) =>
        Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), $f, $o, $n)",
            null, ("$id", id), ("$f", field), ("$o", old), ("$n", value));

    private Ticket RequireTicket(string id) => Ticket(id)?.Ticket ?? throw new KeyNotFoundException($"No ticket {id}.");

    private Ticket RequireOpen(string id)
    {
        var t = RequireTicket(id);
        return t.Status == TicketRules.Open ? t : throw new InvalidOperationException($"{t.Id} is {t.Status}; only open tickets can be approved or rejected.");
    }

    /// <summary>Runs <paramref name="work"/> in one write transaction every command in it joins; thrown, it's rolled back.
    /// Inside one already (<see cref="Record"/> runs a change in its own), it joins that one.</summary>
    private void InWrite(Action work)
    {
        if (ambient is not null)
        {
            work();
            return;
        }
        using var tx = Begin();
        work();
        tx.Commit();
    }
}
