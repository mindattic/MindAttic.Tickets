using System.Globalization;

namespace MindAttic.Tickets.Data;

/// <summary>One history row the review reads: <see cref="Old"/> and <see cref="New"/> only for the short fields it judges by.</summary>
public sealed record TrailEvent(string Field, DateTime AtUtc, string? Old, string? New);

/// <summary>An open ticket's history and notes, oldest first, as the review reads them (M.TIX-T1057).</summary>
public sealed record ReviewTrail(IReadOnlyList<TrailEvent> Events, IReadOnlyList<TicketNote> Notes)
{
    public static readonly ReviewTrail None = new([], []);

    /// <summary>How many history rows and notes it has. Both only ever grow, so the same count later means nothing about the
    /// ticket (status, links, labels, claim, notes) changed in between.</summary>
    public (int Events, int Notes) Marker => (Events.Count, Notes.Count);

    /// <summary>When it last changed other than by the review itself; null when it has no history.</summary>
    public DateTime? LastChangeUtc => Latest(Events.Where(e => !IsReviews(e)).Select(e => e.AtUtc)
        .Concat(Notes.Where(n => n.Author != TicketsDb.ReviewAuthor).Select(n => TicketsDb.ReviewTime(n.At))));

    /// <summary>When someone last did something about it: <see cref="LastChangeUtc"/> without the estimates and reservations
    /// written for it in bulk.</summary>
    public DateTime? LastTouchUtc => Latest(Events.Where(e => !IsReviews(e) && e.Field is not ("estimate" or "reserved")).Select(e => e.AtUtc)
        .Concat(Notes.Where(n => n.Author != TicketsDb.ReviewAuthor).Select(n => TicketsDb.ReviewTime(n.At))));

    private static DateTime? Latest(IEnumerable<DateTime> times) => times.Select(t => (DateTime?)t).Max();

    private static bool IsReviews(TrailEvent e) => e.Field == TicketsDb.ReviewEvent
        || (e.Field == "label" && TicketsDb.ProposalLabels.Contains(e.New ?? e.Old ?? ""));
}

/// <summary>What <c>tickets ticket review</c> reads and writes (M.TIX-T1057, docs: the Foreman's review).</summary>
public sealed partial class TicketsDb
{
    /// <summary>Who the review writes as, in notes and as a close's <see cref="ClosedByEvent"/>.</summary>
    public const string ReviewAuthor = "foreman";

    /// <summary>The history field the review's own answers are kept under.</summary>
    public const string ReviewEvent = "review";

    /// <summary>The label of a ticket the review proposes closing as obsolete, until the owner accepts or declines.</summary>
    public const string ProposedObsoleteLabel = "proposed-obsolete";

    /// <summary>The label of a feature the review proposes another rank for, until the owner accepts or declines.</summary>
    public const string ProposedRankLabel = "proposed-rank";

    public static readonly IReadOnlyList<string> ProposalLabels = [ProposedObsoleteLabel, ProposedRankLabel];

    /// <summary>How the note of a close by the review begins.</summary>
    public const string ReviewCloseNote = "closed by the Foreman's review: ";

    /// <summary>Every open ticket of <paramref name="repo"/> → its history and notes, in two queries.</summary>
    public IReadOnlyDictionary<string, ReviewTrail> ReviewTrails(string repo)
    {
        const string open = "WHERE t.status = 'open' AND t.repo = ";
        // The long texts (a description's old and new body) aren't fetched: that they changed is enough.
        const string shortOnly = "e.field IN ('label', 'review', 'link', 'working', 'priority', 'reopen')";
        var events = Rows($"SELECT e.ticket_id, e.field, e.at, CASE WHEN {shortOnly} THEN e.old END, CASE WHEN {shortOnly} THEN e.new END " +
                "FROM ticket_events e JOIN tickets t ON t.id = e.ticket_id " + open + RepoNamed("$r") + " ORDER BY e.seq",
            r => (Id: r.GetString(0), Event: new TrailEvent(r.GetString(1), ReviewTime(r.GetString(2)), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4))),
            ("$r", repo)).ToLookup(x => x.Id, x => x.Event, StringComparer.OrdinalIgnoreCase);
        var notes = Rows("SELECT n.seq, t.id, n.author, n.at, n.markdown FROM ticket_notes n JOIN tickets t ON t.id = n.ticket_id COLLATE NOCASE " +
                open + RepoNamed("$r") + " ORDER BY n.seq",
            r => new TicketNote(Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)),
            ("$r", repo)).ToLookup(n => n.TicketId, StringComparer.OrdinalIgnoreCase);
        return events.Select(g => g.Key).Union(notes.Select(g => g.Key), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, id => new ReviewTrail([.. events[id]], [.. notes[id]]), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Which of <paramref name="ids"/> a CLI on any machine of the mesh holds, each with who; empty when this machine
    /// isn't in a mesh. Null when it is and the claims can't be read here, so nothing may be taken as free.</summary>
    public IReadOnlyDictionary<string, string>? MeshHeld(IReadOnlyCollection<string> ids, MeshFence? fence) => MeshHeld(ids, fence, hold: false);

    private Dictionary<string, string>? MeshHeld(IReadOnlyCollection<string> ids, MeshFence? fence, bool hold)
    {
        var held = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (fence is null) return held;
        if (server is null || OfflineCopyFrom is not null || !fence.Fences(server.ConnectionString)) return null;
        foreach (var chunk in ids.Select(i => i.ToUpperInvariant()).Distinct().Chunk(1000))
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = fence.CheckSql(chunk.Length, hold);
            cmd.Transaction = ambient;
            for (var i = 0; i < chunk.Length; i++)
            {
                var p = cmd.CreateParameter();
                (p.ParameterName, p.Value) = ("@ticket" + i, chunk[i]);
                cmd.Parameters.Add(p);
            }
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (!r.IsDBNull(1)) held[r.GetString(0)] = $"claimed on {r.GetString(1)}{(r.IsDBNull(2) ? "" : $" by CLI {r.GetInt32(2)}")}";
        }
        return held;
    }

    /// <summary>A stored time as UTC; the earliest there is when it can't be read.</summary>
    internal static DateTime ReviewTime(string at) =>
        DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : DateTime.MinValue;
}
