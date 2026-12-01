using System.Globalization;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Data;

/// <summary>
/// Reads the Roadmap (M.TIX-T540) from the ticket store, read-only: every ticket's row from the process's
/// <see cref="TicketCache"/> (which reads only what changed), the <c>part-of</c> links only when a ticket's parent moved or a
/// link changed, each repo's active milestone and its checks, and closed epics' close times only while one isn't known yet.
/// Call it off the UI thread. A read while the cache hasn't moved and no link changed gives the last tree.
/// </summary>
public sealed class RoadmapSource
{
    /// <summary>The prefix of a milestone's id: a <c>part-of</c> link to one is milestone membership, not a parent.</summary>
    public const string MilestonePrefix = "MS-";

    /// <summary>The level of a ticket whose recent close keeps it on the Roadmap.</summary>
    public const string EpicLevel = "epic";

    private (string? Root, TicketCacheSnapshot Snapshot, int ClosedEpicDays, double Credit, DateTime Day, RoadmapTree Tree)? last;

    // Closed epic → when it closed, by the status it had when its history was read.
    private readonly Dictionary<string, (string Status, DateTime? At)> closedAt = new(StringComparer.OrdinalIgnoreCase);

    // Ticket → its part-of parents (milestones aside), as last read, and the cache snapshot they were read against.
    private IReadOnlyDictionary<string, IReadOnlyList<string>>? parents;
    private TicketCacheSnapshot? parentsOf;
    private volatile bool linksChanged;

    /// <summary>A ticket's links changed (a pushed <c>linked</c> event): the next read reads the links again.</summary>
    public void LinksChanged() => linksChanged = true;

    /// <summary>The Roadmap for the workspace at <paramref name="workspaceRoot"/>; empty when it has no ticket database. Epics
    /// closed within <paramref name="closedEpicDays"/> stay on it; a leaf someone is working counts
    /// <paramref name="workingCredit"/> of done.</summary>
    public RoadmapTree Read(string? workspaceRoot, int closedEpicDays, double workingCredit, DateTime nowUtc)
    {
        using var db = TicketsDb.OpenIfMigrated(workspaceRoot);
        if (db is null) return RoadmapTree.Empty;
        var cache = TicketCache.For(workspaceRoot);
        cache.Refresh(db);
        var snapshot = cache.Snapshot;
        if (last is { } kept && kept.Root == workspaceRoot && ReferenceEquals(kept.Snapshot, snapshot) && !linksChanged
            && kept.ClosedEpicDays == closedEpicDays && kept.Credit == workingCredit && kept.Day == nowUtc.Date)
            return kept.Tree;
        var rows = snapshot.Rows.Values.ToList();
        if (parents is null || linksChanged || ParentMoved(parentsOf, snapshot))
        {
            linksChanged = false;
            parents = db.AllLinks()
                .Where(l => l.Kind == "part-of" && !l.To.StartsWith(MilestonePrefix, StringComparison.OrdinalIgnoreCase))
                .GroupBy(l => l.From, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(l => l.To)], StringComparer.OrdinalIgnoreCase);
        }
        parentsOf = snapshot;
        var cutoff = nowUtc.AddDays(-closedEpicDays);
        var closedEpics = rows.Where(r => r.Status == TicketRules.Closed
            && string.Equals(r.Level?.Trim(), EpicLevel, StringComparison.OrdinalIgnoreCase)).ToList();
        ReadClosedAt(closedEpics, db);
        var recentEpics = closedEpics.Where(r => closedAt.TryGetValue(r.Id, out var c) && c.At is { } at && at >= cutoff)
            .Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tree = RoadmapTree.Build(rows, parents, recentEpics, Milestones(db), workingCredit);
        last = (workspaceRoot, snapshot, closedEpicDays, workingCredit, nowUtc.Date, tree);
        return tree;
    }

    /// <summary>Whether a ticket's parent in <paramref name="now"/> differs from <paramref name="before"/>'s, or a new ticket has one.</summary>
    private static bool ParentMoved(TicketCacheSnapshot? before, TicketCacheSnapshot now) =>
        before is null || (!ReferenceEquals(before, now) && now.Rows.Values.Any(r => before.Rows.TryGetValue(r.Id, out var was)
            ? !string.Equals(was.Parent, r.Parent, StringComparison.OrdinalIgnoreCase)
            : r.Parent is not null));

    /// <summary>Each closed epic's close time not yet known at its status, from one read of every ticket's status history.</summary>
    private void ReadClosedAt(IReadOnlyList<TicketRow> closedEpics, TicketsDb db)
    {
        var unknown = closedEpics.Where(r => !closedAt.TryGetValue(r.Id, out var known) || known.Status != r.Status).ToList();
        if (unknown.Count == 0) return;
        var history = db.StatusHistory().ToLookup(e => e.TicketId, StringComparer.OrdinalIgnoreCase);
        foreach (var r in unknown) closedAt[r.Id] = (r.Status, ClosedAt([.. history[r.Id]]));
    }

    /// <summary>When the ticket's status last changed to closed or won't-do, from its history; null when it never says.</summary>
    internal static DateTime? ClosedAt(IReadOnlyList<TicketEvent> events)
    {
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            if (e.Field == "status" && e.New is TicketRules.Closed or TicketRules.WontDo)
                return DateTime.TryParse(e.At, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var at) ? at : null;
        }
        return null;
    }

    /// <summary>Repo → its first active milestone (in milestone order) and that milestone's checks passed of all; none when the
    /// database has no milestones to read.</summary>
    private static IReadOnlyDictionary<string, (string Id, string Name, long Order, int Passed, int Total)> Milestones(TicketsDb db)
    {
        var map = new Dictionary<string, (string Id, string Name, long Order, int Passed, int Total)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var allChecks = db.MilestoneChecksAll();
            foreach (var m in db.Milestones(MilestoneStates.Active).OrderBy(m => m.Order))
            {
                var repos = m.Repos.Where(r => !map.ContainsKey(r)).ToList();
                if (repos.Count == 0) continue;
                IReadOnlyList<MilestoneCheck> checks = allChecks.TryGetValue(m.Id, out var found) ? found : [];
                foreach (var r in repos) map[r] = (m.Id, m.Name, m.Order, checks.Count(c => c.Passed), checks.Count);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException) { }
        return map;
    }
}
