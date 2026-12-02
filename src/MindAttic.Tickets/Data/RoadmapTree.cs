using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Data;

/// <summary>
/// One ticket on the Roadmap (M.TIX-T540, from M.ORCH-T2382): its level (epic, feature, story, task; levels may skip), who has
/// it, and how far along it is. <see cref="DoneLeaves"/> of <see cref="TotalLeaves"/> are the leaf tasks under it (itself when
/// it has none): a closed one counts 1, one someone is working on the working credit, an open one 0; wont-do ones are left out
/// of both. <see cref="Description"/> is the ticket's markdown description, null when it has none.
/// </summary>
public sealed record RoadmapNode(string Id, string Repo, string Name, string Summary, string? Description, string Level, string Status, string? Assignee,
    string? WorkingLogin, long Priority, IReadOnlyList<RoadmapNode> Children, double DoneLeaves, int TotalLeaves)
{
    /// <summary>Done leaves over all leaves, 0 to 1; a node with no counted leaf is done when it's closed.</summary>
    public double Fraction => TotalLeaves == 0 ? (Status == TicketRules.Closed ? 1 : 0) : DoneLeaves / TotalLeaves;

    /// <summary>Whoever is working on it now, else whoever it's assigned to.</summary>
    public string? Who => WorkingLogin ?? Assignee;

    /// <summary>Open leaf tasks under it (itself when it's an open leaf).</summary>
    public int OpenTasks => Children.Count == 0 ? (Status == TicketRules.Open ? 1 : 0) : Children.Sum(c => c.OpenTasks);

    /// <summary>Every open leaf task under it (itself when it's one), by who it's assigned to (M.TIX-T733): unassigned ones
    /// aren't counted, since nobody's picker entry would hold them.</summary>
    public void CountOpenTasks(Dictionary<string, int> counts)
    {
        if (Children.Count == 0)
        {
            if (Status == TicketRules.Open && Assignee is { } a) counts[a] = counts.GetValueOrDefault(a) + 1;
        }
        else foreach (var c in Children) c.CountOpenTasks(counts);
    }

    /// <summary>It and every ticket under it that's open, top down, each once: what assigning the whole branch assigns.</summary>
    public IReadOnlyList<string> OpenBranch()
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<RoadmapNode>([this]);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node.Id)) continue;
            if (node.Status == TicketRules.Open) ids.Add(node.Id);
            for (var i = node.Children.Count - 1; i >= 0; i--) stack.Push(node.Children[i]);
        }
        return ids;
    }
}

/// <summary>One repo on the Roadmap: its active milestone and that milestone's acceptance checks, and its top-level tickets.</summary>
public sealed record RoadmapRepo(string Repo, string? MilestoneId, string? Milestone, long MilestoneOrder, int ChecksPassed,
    int ChecksTotal, IReadOnlyList<RoadmapNode> Epics)
{
    public double DoneLeaves => Epics.Sum(e => e.DoneLeaves);
    public int TotalLeaves => Epics.Sum(e => e.TotalLeaves);
    public double Fraction => TotalLeaves == 0 ? 0 : DoneLeaves / TotalLeaves;
    public int OpenTasks => Epics.Sum(e => e.OpenTasks);
}

/// <summary>How the Roadmap's repos are ordered: by their active milestone's portfolio order, least done first, or most open
/// tasks first.</summary>
public enum RoadmapSort { Portfolio, LeastDone, MostOpen }

/// <summary>
/// The whole Roadmap (M.TIX-T540): every repo with open work, each open ticket under its <c>part-of</c> parents, with every
/// descendant and ancestor (closed or not) so the percents are right.
/// </summary>
public sealed record RoadmapTree(IReadOnlyList<RoadmapRepo> Repos)
{
    public static readonly RoadmapTree Empty = new([]);

    public double Fraction
    {
        get
        {
            var total = Repos.Sum(r => r.TotalLeaves);
            return total == 0 ? 0 : Repos.Sum(r => r.DoneLeaves) / total;
        }
    }

    /// <summary>Repos with an active milestone.</summary>
    public int ActiveMilestones => Repos.Count(r => r.MilestoneId is not null);

    /// <summary>Every assignee's open leaf tasks across every repo, by their normalized email (M.TIX-T733): the Assign to…
    /// picker's task counts, so they read the same whichever repo's roadmap is open.</summary>
    public IReadOnlyDictionary<string, int> OpenTasksByAssignee()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in Repos) foreach (var epic in repo.Epics) epic.CountOpenTasks(counts);
        return counts;
    }

    /// <summary>The repos whose name or milestone holds <paramref name="filter"/> (all for an empty one), in
    /// <paramref name="sort"/> order.</summary>
    public IReadOnlyList<RoadmapRepo> Shown(string? filter, RoadmapSort sort)
    {
        var shown = Repos.Where(r => string.IsNullOrEmpty(filter) || r.Repo.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (r.Milestone?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false));
        return [.. sort switch
        {
            RoadmapSort.LeastDone => shown.OrderBy(r => r.Fraction),
            RoadmapSort.MostOpen => shown.OrderByDescending(r => r.OpenTasks),
            _ => shown,
        }];
    }

    /// <summary>The repo named <paramref name="repo"/>, or the repo and the path of ids down to the ticket
    /// <paramref name="id"/>; null when neither is in the tree.</summary>
    public IReadOnlyList<string>? PathTo(string? repo, string? id)
    {
        foreach (var r in Repos)
        {
            if (id is null)
            {
                if (string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase)) return [r.Repo];
                continue;
            }
            foreach (var e in r.Epics)
                if (Find(e, id, []) is { } found) return [r.Repo, .. found];
        }
        return null;

        static List<string>? Find(RoadmapNode node, string id, List<string> trail)
        {
            trail = [.. trail, node.Id];
            if (string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase)) return trail;
            foreach (var c in node.Children)
                if (Find(c, id, trail) is { } found) return found;
            return null;
        }
    }

    /// <summary>
    /// Builds the tree from ticket rows already read. <paramref name="parents"/> is ticket → its <c>part-of</c> targets,
    /// milestone targets already dropped. <paramref name="keptClosed"/> are closed tickets shown as though open (recently
    /// closed epics). <paramref name="milestones"/> is repo → its active milestone and that milestone's checks.
    /// </summary>
    public static RoadmapTree Build(IEnumerable<TicketRow> rows, IReadOnlyDictionary<string, IReadOnlyList<string>> parents,
        IReadOnlySet<string> keptClosed, IReadOnlyDictionary<string, (string Id, string Name, long Order, int Passed, int Total)> milestones,
        double workingCredit)
    {
        var byId = new Dictionary<string, TicketRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in rows)
            if (t.Status != TicketRules.WontDo) byId.TryAdd(t.Id, t);
        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (child, ps) in parents)
        {
            if (!byId.ContainsKey(child)) continue;
            foreach (var p in ps.Where(byId.ContainsKey))
            {
                if (!children.TryGetValue(p, out var list)) children[p] = list = [];
                list.Add(child);
            }
        }

        // Open tickets and kept closed ones, then their ancestors, then everything under those.
        var seeds = byId.Values.Where(t => t.Status == TicketRules.Open || keptClosed.Contains(t.Id)).Select(t => t.Id).ToList();
        var up = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>(seeds);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!up.Add(id)) continue;
            if (parents.TryGetValue(id, out var ps))
                foreach (var p in ps.Where(byId.ContainsKey)) stack.Push(p);
        }
        var roots = up.Where(id => !parents.TryGetValue(id, out var ps) || !ps.Any(byId.ContainsKey)).ToList();

        RoadmapNode Node(string id, HashSet<string> path)
        {
            var row = byId[id];
            path.Add(id);
            var kids = children.TryGetValue(id, out var list)
                ? [.. list.Where(c => !path.Contains(c)).Distinct(StringComparer.OrdinalIgnoreCase).Select(c => Node(c, path))
                    .OrderByDescending(n => n.Priority).ThenBy(n => TicketRules.ParseNumber(n.Id) ?? int.MaxValue)]
                : new List<RoadmapNode>();
            path.Remove(id);
            var login = string.IsNullOrWhiteSpace(row.Login) ? null : row.Login;
            double done;
            int total;
            if (kids.Count == 0 || kids.Sum(k => k.TotalLeaves) == 0)
            {
                total = 1;
                done = row.Status == TicketRules.Closed ? 1 : login is not null ? workingCredit : 0;
            }
            else
            {
                total = kids.Sum(k => k.TotalLeaves);
                done = kids.Sum(k => k.DoneLeaves);
            }
            var summary = row.Summary.Split('\n', 2)[0].Trim();
            var level = string.IsNullOrWhiteSpace(row.Level) ? "task" : row.Level.Trim().ToLowerInvariant();
            return new RoadmapNode(id, row.Repo, string.IsNullOrWhiteSpace(row.Name) ? summary : row.Name, summary, row.Description,
                level, row.Status, TicketsDb.NormalizeEmail(row.Assignee), login, row.Priority, kids, done, total);
        }

        var byRepo = roots.Select(id => Node(id, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
            .ToLookup(n => n.Repo, StringComparer.OrdinalIgnoreCase);
        var repoNames = byRepo.Select(g => g.Key).Union(milestones.Keys, StringComparer.OrdinalIgnoreCase);
        return new([.. repoNames.Select(r =>
            {
                var m = milestones.TryGetValue(r, out var found) ? found : default((string Id, string Name, long Order, int Passed, int Total)?);
                return new RoadmapRepo(r, m?.Id, m?.Name, m?.Order ?? long.MaxValue, m?.Passed ?? 0, m?.Total ?? 0,
                    [.. byRepo[r].OrderByDescending(n => n.Priority).ThenBy(n => TicketRules.ParseNumber(n.Id) ?? int.MaxValue)]);
            })
            .OrderBy(r => r.MilestoneOrder).ThenBy(r => r.Repo, StringComparer.OrdinalIgnoreCase)]);
    }
}
