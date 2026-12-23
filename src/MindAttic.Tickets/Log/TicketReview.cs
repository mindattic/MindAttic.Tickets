using System.Globalization;
using System.Text.RegularExpressions;
using MindAttic.Tickets.Data;

namespace MindAttic.Tickets.Log;

/// <summary>How sure a finding is: <see cref="Clear"/> has evidence enough to act on; <see cref="Order"/> is about the queue;
/// <see cref="Doubtful"/> needs a judgement and is only ever proposed; <see cref="Waiting"/> already is.</summary>
public enum ReviewGrade { Clear, Order, Doubtful, Waiting }

/// <summary>One thing the review found about an open ticket.</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="Kind">One of <see cref="TicketReview"/>'s kinds.</param>
/// <param name="Grade">How sure it is.</param>
/// <param name="Evidence">What says so.</param>
/// <param name="Action">What <c>--apply</c> would do, or that it's only reported.</param>
public sealed record ReviewFinding(string TicketId, string Kind, ReviewGrade Grade, string Evidence, string Action)
{
    /// <summary>The ticket that replaces it, or the commit that did it.</summary>
    public string? By { get; init; }

    /// <summary>The priority it would take.</summary>
    public long? Priority { get; init; }

    /// <summary>Whether <c>--apply</c> acts on it.</summary>
    public bool Applies { get; init; }
}

/// <summary>What one review of a repo found; <see cref="Worked"/> are the open tickets left alone because someone is on them.</summary>
public sealed record ReviewReport(string Repo, IReadOnlyList<ReviewFinding> Findings, IReadOnlyDictionary<string, string> Worked)
{
    /// <summary>The snapshot the findings were made on: each open ticket's history, for the check made again as one is written.</summary>
    public IReadOnlyDictionary<string, ReviewTrail> Trails { get; init; } = new Dictionary<string, ReviewTrail>();
}

/// <summary>The review's limits.</summary>
/// <param name="QuietHours">How long ago the newest commit naming a ticket must be before it counts as finished.</param>
/// <param name="StaleDays">How long a ticket goes untouched before it is worth a judgement. Age alone never closes one.</param>
public sealed record ReviewOptions(double QuietHours = ReviewOptions.DefaultQuietHours, double StaleDays = ReviewOptions.DefaultStaleDays)
{
    public const double DefaultQuietHours = 24;
    public const double DefaultStaleDays = 30;
}

/// <summary>
/// Which open tickets of a repo are finished, replaced or out of order (M.TIX-T1057), by rule and without a model. It reads one
/// snapshot and writes nothing. A ticket someone is on (a session, a mesh claim, uncommitted files) is left out of everything.
/// </summary>
public static partial class TicketReview
{
    public const string Superseded = "superseded", Duplicate = "duplicate", Done = "done";
    public const string NoPriority = "no-priority", OwnPriority = "own-priority", Unapproved = "waits-on-unapproved", WontDoPrerequisite = "waits-on-wont-do", Unseated = "unseated";
    public const string Alike = "alike", NamedByCommit = "named-by-commit", Stale = "untouched", Proposal = "proposed";

    private const string ReportOnly = "reported only";
    private const string Judge = "needs a judgement; only ever proposed to the owner";

    [GeneratedRegex(@"\b(wip|partial(ly)?|part\s+(one|two|\d+|of)|first\s+(part|half|step|pass)|half\s+of|start(s|ed)?\s+on|step\s+\d+|revert(s|ed)?|undo(es)?|back\s+out|temporar(y|ily))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Unfinished();

    [GeneratedRegex(@"\b(diagnos\w*|investigat\w*|experiment\w*|(in|after|on)\s+the\s+next\s+run)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OpenEnded();

    [GeneratedRegex(@"\b(part|partly|partial|partially|half|some of)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OnlyPartly();

    /// <summary>What there is to judge by, read once.</summary>
    private sealed class Facts
    {
        public required TicketGraph Graph { get; init; }
        public required IReadOnlyDictionary<string, IReadOnlyList<string>> Labels { get; init; }
        public required IReadOnlyDictionary<string, (string Approval, long Priority)> Queue { get; init; }
        public required IReadOnlyDictionary<string, ReviewTrail> Trails { get; init; }
        public required ILookup<string, MainCommit> Commits { get; init; }
        public required ReviewOptions Options { get; init; }
        public required DateTime NowUtc { get; init; }

        public IReadOnlyList<string> LabelsOf(string id) => Labels.GetValueOrDefault(id) ?? [];
        public ReviewTrail TrailOf(string id) => Trails.GetValueOrDefault(id) ?? ReviewTrail.None;
        public long PriorityOf(string id) => Queue.TryGetValue(id, out var q) ? q.Priority : 0;

        /// <summary>Whether it may be worked: approved, or a fix, which needs no approval.</summary>
        public bool MayWork(GraphNode n) => n.Type == "fix" || (Queue.TryGetValue(n.Id, out var q) && q.Approval == TicketsDb.Approved);
    }

    /// <summary>Reviews <paramref name="repo"/>'s open tickets. <paramref name="commits"/> are those on origin/main;
    /// <paramref name="worked"/> are tickets known to be worked beyond what <c>ticket_work</c> says, each with why.</summary>
    public static ReviewReport Find(TicketsDb db, string repo, IReadOnlyList<MainCommit> commits, ReviewOptions options, DateTime nowUtc,
        IReadOnlyDictionary<string, string>? worked = null)
    {
        var f = new Facts
        {
            Graph = db.Graph(), Labels = db.AllLabels(), Queue = db.QueueStates(), Trails = db.ReviewTrails(repo), Options = options, NowUtc = nowUtc,
            Commits = commits.SelectMany(c => c.Names.Select(id => (id, c))).ToLookup(x => x.id, x => x.c, StringComparer.OrdinalIgnoreCase),
        };
        var busy = new Dictionary<string, string>(worked ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (id, w) in db.WorkStates())
            if (w.IsWorking) busy.TryAdd(id, $"worked by {w.Identity}");
        var open = f.Graph.Tickets.Where(n => n.IsOpen && string.Equals(n.Repo, repo, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => TicketRules.ParseNumber(n.Id) ?? 0).ToList();
        var free = open.Where(n => !busy.ContainsKey(n.Id)).ToList();

        var findings = new List<ReviewFinding>();
        var settled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in free)
        {
            if (f.LabelsOf(n.Id).Where(TicketsDb.ProposalLabels.Contains).ToList() is { Count: > 0 } proposed)
            {
                settled.Add(n.Id);
                findings.Add(new(n.Id, Proposal, ReviewGrade.Waiting, string.Join(", ", proposed), $"waits for the owner: tickets ticket review accept|decline {n.Id}"));
            }
            else if (FirstClear(Replaced(f, n), () => DoneByCommit(f, n)) is { } found)
            {
                if (found.Grade == ReviewGrade.Clear) settled.Add(n.Id);
                findings.Add(found);
            }
        }
        findings.AddRange(free.Where(n => !settled.Contains(n.Id)).SelectMany(n => OrderFaults(f, n)));
        findings.AddRange(AlikePairs(f, [.. free.Where(n => !settled.Contains(n.Id))]));
        findings.AddRange(free.Where(n => !settled.Contains(n.Id)).Select(n => Untouched(f, n)).OfType<ReviewFinding>());
        return new ReviewReport(repo, [.. findings.OrderBy(x => x.Grade)],
            open.Where(n => busy.ContainsKey(n.Id)).ToDictionary(n => n.Id, n => busy[n.Id], StringComparer.OrdinalIgnoreCase)) { Trails = f.Trails };
    }

    /// <summary>The clear one of the two when there is one, else either.</summary>
    private static ReviewFinding? FirstClear(ReviewFinding? replaced, Func<ReviewFinding?> done) =>
        replaced is { Grade: ReviewGrade.Clear } ? replaced : done() is { } d && (replaced is null || d.Grade == ReviewGrade.Clear) ? d : replaced;

    /// <summary>The tickets that say they replace <paramref name="id"/>, each with the kind of finding and the link's note.</summary>
    private static IEnumerable<(string By, string Kind, string? Note)> Replacements(TicketGraph g, string id) =>
        g.In(id, "supersedes").Select(e => (e.From, Superseded, e.Note)).Concat(g.Out(id, "duplicates").Select(e => (e.To, Duplicate, e.Note)));

    /// <summary>The ticket that stands in for <paramref name="id"/> in the end: a replacement that isn't wont-do, or what replaces
    /// that one; null when none does.</summary>
    private static (string By, string Kind, string? Note)? Survivor(TicketGraph g, string id, HashSet<string> seen)
    {
        foreach (var r in Replacements(g, id))
        {
            if (!seen.Add(r.By) || g.Node(r.By) is not { IsTicket: true } node) continue;
            if (node.Status != TicketRules.WontDo) return r with { By = node.Id };
            if (Survivor(g, node.Id, seen) is { } further) return r with { By = further.By };
        }
        return null;
    }

    /// <summary>A ticket a <c>supersedes</c> or <c>duplicates</c> link says is replaced: clear when nothing speaks against it.</summary>
    private static ReviewFinding? Replaced(Facts f, GraphNode n)
    {
        if (Survivor(f.Graph, n.Id, new(StringComparer.OrdinalIgnoreCase) { n.Id }) is not { } r) return null;
        var by = f.Graph.Node(r.By);
        var said = r.Kind == Superseded ? $"superseded by {by.Id} ({by.Status})" : $"duplicate of {by.Id} ({by.Status})";
        var against = new List<string>();
        if (ReplacedBy(f.Graph, by.Id).Contains(n.Id)) against.Add("each says it replaces the other");
        if (r.Note is { } note && OnlyPartly().IsMatch(note)) against.Add($"the link says \"{note}\"");
        if (by.IsOpen && f.MayWork(n) && !f.MayWork(by)) against.Add($"{by.Id} isn't approved and it is");
        if (f.Graph.Children(n.Id).Count(c => c.IsOpen) is > 0 and var children) against.Add($"{children} open part{(children == 1 ? "" : "s")} under it");
        // Its dependents would stop waiting before the replacement is built.
        if (by.IsOpen && f.Graph.RequiredBy(n.Id).FirstOrDefault(d => d.IsOpen && !d.Id.Equals(by.Id, StringComparison.OrdinalIgnoreCase)
                && !f.Graph.Reach(d.Id, TicketsDb.RequiresKind, down: false).Contains(by.Id, StringComparer.OrdinalIgnoreCase)) is { } dependent)
            against.Add($"{dependent.Id} waits for it and not for {by.Id}");
        var events = f.TrailOf(n.Id).Events;
        var linked = LastIndex(events, e => e.Field == "link" && e.New?.Contains(by.Id, StringComparison.OrdinalIgnoreCase) == true);
        if (LastIndex(events, e => e.Field == TicketsDb.ReopenEvent) > linked) against.Add("it was reopened since");
        against.AddRange(KeptOpen(f, n.Id));
        return against.Count == 0
            ? new(n.Id, r.Kind, ReviewGrade.Clear, said, $"wont-do, ref \"{RefFor(r.Kind, by.Id)}\"") { By = by.Id, Applies = true }
            : new(n.Id, r.Kind, ReviewGrade.Doubtful, $"{said}, but {string.Join("; ", against)}", Judge) { By = by.Id };
    }

    /// <summary>The Ref a ticket closed as <paramref name="kind"/> gets.</summary>
    internal static string RefFor(string kind, string by) => kind switch { Superseded => $"superseded by {by}", Duplicate => $"duplicate of {by}", _ => by };

    /// <summary>Everything that replaces <paramref name="id"/>, directly or through others.</summary>
    private static HashSet<string> ReplacedBy(TicketGraph g, string id)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new Queue<string>([id]);
        while (next.TryDequeue(out var x))
            foreach (var (by, _, _) in Replacements(g, x))
                if (found.Add(by)) next.Enqueue(by);
        return found;
    }

    /// <summary>What keeps a ticket open whatever the evidence: it waits on the owner or a test gate, stands for good, or the
    /// review closed it once and someone opened it again.</summary>
    private static IEnumerable<string> KeptOpen(Facts f, string id)
    {
        foreach (var label in f.LabelsOf(id).Where(l => TicketsDb.OwnerStepLabels.Contains(l) || l.StartsWith("gate:", StringComparison.Ordinal) || l == TicketsDb.ContinuousLabel))
            yield return $"it is labelled {label}";
        if (f.TrailOf(id).Notes.Any(n => n.Markdown.StartsWith(TicketsDb.ReviewCloseNote, StringComparison.Ordinal)))
            yield return "the review closed it before and it was reopened";
    }

    /// <summary>A task or fix whose commit is on origin/main: clear when every rule holds, else doubtful with what doesn't. A
    /// commit newer than the quiet time says nothing yet: its work may still be going on.</summary>
    private static ReviewFinding? DoneByCommit(Facts f, GraphNode n)
    {
        if (!IsLeaf(f, n)) return null;
        var commits = f.Commits[n.Id].OrderByDescending(c => c.AtUtc).ToList();
        if (commits.Count == 0 || f.NowUtc - commits[0].AtUtc < TimeSpan.FromHours(f.Options.QuietHours)) return null;
        var against = new List<string>();
        // One that names other tickets too (a database sync, a batch) may not hold this one's work.
        var own = commits.FirstOrDefault(c => c.EndsIn(n.Id) && c.Names.Count == 1);
        var last = own ?? commits[0];
        if (own is null) against.Add("no commit is for it alone");
        else if (commits.FirstOrDefault(c => Unfinished().IsMatch(c.Subject)) is { } part) against.Add($"{part.ShortHash} reads as unfinished or undone");
        // One ticket is one commit, so a second means work that came in pieces, and nothing says which piece is the last.
        if (commits.Count > 1) against.Add($"{commits.Count} commits name it");
        // A commit on a question may only help to answer it.
        if (OpenEnded().Match(n.Summary ?? "") is { Success: true } asks) against.Add($"it asks to find something out (\"{asks.Value}\")");
        else if (OpenEnded().Match(last.Subject) is { Success: true } awaits) against.Add($"its commit awaits an answer (\"{awaits.Value}\")");
        if (f.Graph.Prerequisites(n.Id).Where(p => p.IsOpen).Select(p => p.Id).ToList() is { Count: > 0 } waits) against.Add($"it still requires {string.Join(", ", waits)}");
        var trail = f.TrailOf(n.Id);
        // Whatever is said after the work landed is about what's left: a note to watch it, a reopening, a new description.
        var after = last.AtUtc;
        if (trail.Events.Any(e => e.AtUtc >= after && e.Field == TicketsDb.ReopenEvent)) against.Add("it was reopened since");
        if (trail.Notes.Any(x => TicketsDb.ReviewTime(x.At) >= after && x.Author != TicketsDb.ReviewAuthor)) against.Add("it was noted since");
        if (trail.Events.Any(e => e.AtUtc > after && (e.Field is "description" or "summary" || (e.Field == "working" && e.New is not null)))) against.Add("it was changed or claimed since");
        against.AddRange(KeptOpen(f, n.Id));
        var said = $"commit {last.ShortHash} of {last.AtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: {last.Subject}";
        return against.Count == 0
            ? new(n.Id, Done, ReviewGrade.Clear, said, $"closed, ref {last.ShortHash}") { By = last.Hash, Applies = true }
            : new(n.Id, NamedByCommit, ReviewGrade.Doubtful, $"{said}, but {string.Join("; ", against)}", Judge) { By = last.Hash };
    }

    /// <summary>A task, or a fix with no other level, that nothing is part of.</summary>
    private static bool IsLeaf(Facts f, GraphNode n) =>
        (TicketsDb.LevelOf(f.LabelsOf(n.Id)) is var level && (level == TicketsDb.LevelTask || (level is null && n.Type == "fix"))) && f.Graph.Children(n.Id).Count == 0;

    private static IEnumerable<ReviewFinding> OrderFaults(Facts f, GraphNode n)
    {
        var above = f.Graph.Reach(n.Id, TicketsDb.PartOf, down: false);
        var level = TicketsDb.LevelOf(f.LabelsOf(n.Id));
        if (level != TicketsDb.LevelEpic && !TicketsDb.IsEpic(f.LabelsOf(n.Id))
            && !above.Any(a => TicketsDb.LevelOf(f.LabelsOf(a)) == TicketsDb.LevelFeature || TicketsDb.IsEpic(f.LabelsOf(a))))
            yield return new(n.Id, Unseated, ReviewGrade.Order, "no feature or epic above it", ReportOnly);
        if (IsLeaf(f, n) && above.FirstOrDefault(a => TicketsDb.LevelOf(f.LabelsOf(a)) == TicketsDb.LevelFeature && f.Graph.Node(a).IsOpen) is { } feature)
        {
            var (own, its) = (f.PriorityOf(n.Id), f.PriorityOf(feature));
            // A priority someone set, 0 included, is their word and stays.
            var set = f.TrailOf(n.Id).Events.Any(e => e.Field == "priority");
            if (own == 0 && its != 0 && !set)
                yield return new(n.Id, NoPriority, ReviewGrade.Order, $"no priority; its feature {feature} has {its}", $"priority {its}") { By = feature, Priority = its, Applies = true };
            else if (own != its)
                yield return new(n.Id, OwnPriority, ReviewGrade.Order, $"priority {own}; its feature {feature} has {its}", ReportOnly + ": it may be the owner's bump") { By = feature };
        }
        if (!f.MayWork(n)) yield break;
        foreach (var p in f.Graph.Prerequisites(n.Id))
            if (p.Status == TicketRules.WontDo) yield return new(n.Id, WontDoPrerequisite, ReviewGrade.Order, $"approved, but requires {p.Id}, which is wont-do", ReportOnly) { By = p.Id };
            else if (p.IsOpen && !f.MayWork(p)) yield return new(n.Id, Unapproved, ReviewGrade.Order, $"approved, but requires {p.Id}, which isn't", ReportOnly) { By = p.Id };
    }

    /// <summary>Open tickets whose summary reads like an older one's they aren't linked to, each with the one most like it.</summary>
    private static IEnumerable<ReviewFinding> AlikePairs(Facts f, IReadOnlyList<GraphNode> newestFirst)
    {
        var words = newestFirst.Select(n => TicketSimilarity.Words(n.Summary ?? "")).ToList();
        for (var i = 0; i < newestFirst.Count; i++)
        {
            var (best, score) = (-1, 0.0);
            for (var j = i + 1; j < newestFirst.Count; j++)
                if (TicketSimilarity.Score(words[i], words[j]) is var s && s >= TicketSimilarity.Threshold && s > score && !Linked(f.Graph, newestFirst[i].Id, newestFirst[j].Id))
                    (best, score) = (j, s);
            if (best >= 0)
                yield return new(newestFirst[i].Id, Alike, ReviewGrade.Doubtful,
                    string.Create(CultureInfo.InvariantCulture, $"reads {score:P0} like {newestFirst[best].Id}: {newestFirst[best].Summary}"), Judge) { By = newestFirst[best].Id };
        }
    }

    private static bool Linked(TicketGraph g, string a, string b) =>
        g.Out(a).Any(e => e.To.Equals(b, StringComparison.OrdinalIgnoreCase)) || g.In(a).Any(e => e.From.Equals(b, StringComparison.OrdinalIgnoreCase));

    private static ReviewFinding? Untouched(Facts f, GraphNode n) =>
        IsLeaf(f, n) && f.TrailOf(n.Id).LastTouchUtc is { } last && f.NowUtc - last >= TimeSpan.FromDays(f.Options.StaleDays)
            ? new(n.Id, Stale, ReviewGrade.Doubtful, $"nothing has happened to it since {last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", Judge) : null;

    private static int LastIndex(IReadOnlyList<TrailEvent> events, Func<TrailEvent, bool> match)
    {
        for (var i = events.Count - 1; i >= 0; i--)
            if (match(events[i])) return i;
        return -1;
    }
}
