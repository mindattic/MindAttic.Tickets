using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using MindAttic.Tickets.Repos;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>One ticket as the plan reasoning sees it: what it is, what it says, and what it waits for.</summary>
public sealed record PlanItem(string Id, string? Name, string Summary, string Type, string Status, string? Level,
    IReadOnlyList<string> Labels, string? Description, IReadOnlyList<string> Requires);

/// <summary>
/// Everything <c>tickets reason</c> and <c>tickets gaps</c> hand the model about a container (M.TIX-T549, M.TIX-T550):
/// the container, its part-of children, the repo's docs/SPEC.md section for it and docs/ECOSYSTEM.md's owner table.
/// Gathered deterministically (children in ID order) so the same plan always builds the same prompt.
/// A repo container has no ticket: its children are the repo's open epics and its acceptance is the whole SPEC.
/// </summary>
public sealed record PlanContext(string Repo, PlanItem? Container, IReadOnlyList<PlanItem> Children, string? Spec, string? OwnerTable,
    IReadOnlyList<string> SubtreeRequires, string? Interfaces, IReadOnlySet<string> KnownIds)
{
    public static PlanContext ForTicket(TicketsDb db, Workspace ws, string id, int specChars)
    {
        var (repo, ticket) = db.Ticket(id) ?? throw new InvalidOperationException($"No ticket {id}.");
        var children = db.Links(ticket.Id)
            .Where(l => l.Kind == TicketsDb.PartOf && l.To.Equals(ticket.Id, StringComparison.OrdinalIgnoreCase))
            .Select(l => db.Ticket(l.From)).OfType<(string Repo, Ticket Ticket)>()
            .Select(c => Item(db, c.Ticket)).OrderBy(c => c.Id, TicketIdComparer.Instance).ToList();
        var spec = ReadSpec(ws, repo);
        var container = Item(db, ticket);
        return new(repo, container, children, spec is null ? null : Cap(SpecSection(spec, ticket.Id) ?? BeforeInterfaces(spec), specChars),
            ReadOwnerTable(ws), SubtreeRequiresOf(db, ticket.Id), spec is null ? null : InterfacesSection(spec), KnownIdsOf(db, container, children));
    }

    /// <summary>
    /// The plan context for a milestone (M.TIX-T610), an <c>MS-n</c> id: not a ticket, so it has no level, labels or
    /// requires of its own, and no repo SPEC section (it can span several). Its Goal stands in for a summary and its
    /// design (<see cref="TicketsDb.Milestone(string)"/>'s <c>Design</c>, set by a previous <c>tickets reason</c>) for a
    /// description, so the model sees what it wrote last time. Its children are its direct part-of members.
    /// </summary>
    public static PlanContext ForMilestone(TicketsDb db, Workspace ws, string id, int specChars)
    {
        var m = db.Milestone(id) ?? throw new InvalidOperationException($"No milestone {id}.");
        var children = db.Links(m.Id)
            .Where(l => l.Kind == TicketsDb.PartOf && l.To.Equals(m.Id, StringComparison.OrdinalIgnoreCase))
            .Select(l => db.Ticket(l.From)).OfType<(string Repo, Ticket Ticket)>()
            .Select(c => Item(db, c.Ticket)).OrderBy(c => c.Id, TicketIdComparer.Instance).ToList();
        var container = new PlanItem(m.Id, m.Name, m.Goal, "milestone", m.State, null, [], m.Design, []);
        return new(string.Join(", ", m.Repos), container, children, null, ReadOwnerTable(ws), SubtreeRequiresOf(db, m.Id), null,
            KnownIdsOf(db, container, children));
    }

    public static PlanContext ForRepo(TicketsDb db, Workspace ws, string repo, int specChars)
    {
        var name = ws.Find(repo)?.Name ?? throw new InvalidOperationException($"No repo named '{repo}' under {ws.Root}.");
        var epics = db.Tickets(name)
            .Where(t => t.Ticket.Status == TicketRules.Open && db.Level(t.Ticket.Id) == TicketsDb.LevelEpic)
            .Select(t => Item(db, t.Ticket)).OrderBy(c => c.Id, TicketIdComparer.Instance).ToList();
        var spec = ReadSpec(ws, name);
        // No one container to root a subtree at (a repo isn't a ticket); each epic's own requires already shows per-item.
        return new(name, null, epics, spec is null ? null : Cap(BeforeInterfaces(spec), specChars), ReadOwnerTable(ws), [],
            spec is null ? null : InterfacesSection(spec), KnownIdsOf(db, null, epics));
    }

    /// <summary>
    /// Every ID a proposal may name: the container, every descendant in its whole part-of subtree (any depth, so a
    /// proposal naming a grandchild isn't mistaken for pointing outside the container, M.TIX-T683), and the same for
    /// each child when there's no single container (the repo case).
    /// </summary>
    private static IReadOnlySet<string> KnownIdsOf(TicketsDb db, PlanItem? container, IReadOnlyList<PlanItem> children)
    {
        var graph = db.Graph();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (container is not null)
        {
            ids.Add(container.Id);
            ids.UnionWith(graph.Descendants(container.Id).Select(n => n.Id));
        }
        foreach (var child in children)
        {
            ids.Add(child.Id);
            ids.UnionWith(graph.Descendants(child.Id).Select(n => n.Id));
        }
        return ids;
    }

    internal static PlanItem Item(TicketsDb db, Ticket t)
    {
        var labels = db.Labels(t.Id);
        var requires = db.Links(t.Id)
            .Where(l => l.Kind == TicketsDb.RequiresKind && l.From.Equals(t.Id, StringComparison.OrdinalIgnoreCase))
            .Select(l => l.To).OrderBy(x => x, TicketIdComparer.Instance).ToList();
        return new(t.Id, db.Name(t.Id), t.Summary, t.Type, t.Status, db.Level(t.Id), labels, db.Description(t.Id), requires);
    }

    internal static string? ReadSpec(Workspace ws, string repo) =>
        ws.Find(repo) is { } r && File.Exists(Path.Combine(r.Path, "docs", "SPEC.md")) ? File.ReadAllText(Path.Combine(r.Path, "docs", "SPEC.md")) : null;

    /// <summary>
    /// The SPEC heading that names <paramref name="id"/> (e.g. "### E3. Live site — KYM-T21 — MS-32") and everything under it,
    /// up to the next heading at its level or above; null when no heading names it.
    /// </summary>
    internal static string? SpecSection(string spec, string id)
    {
        var lines = spec.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => HeadingLevel(l) > 0 && NamesId(l, id));
        if (start < 0) return null;
        var level = HeadingLevel(lines[start]);
        var end = start + 1;
        while (end < lines.Length && (HeadingLevel(lines[end]) is 0 || HeadingLevel(lines[end]) > level)) end++;
        return string.Join('\n', lines[start..end]).Trim();
    }

    /// <summary>docs/ECOSYSTEM.md's platform owner table: section 2.1, up to the next heading.</summary>
    internal static string? OwnerSection(string ecosystem)
    {
        var lines = ecosystem.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => HeadingLevel(l) > 0 && l.Contains("platform", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return null;
        var end = start + 1;
        while (end < lines.Length && HeadingLevel(lines[end]) is 0) end++;
        return string.Join('\n', lines[start..end]).Trim();
    }

    /// <summary>A repo's own docs/SPEC.md "## 6." section (Interfaces and dependencies, M.TIX-T636), up to the next
    /// "## " heading; null when there's no such section.</summary>
    internal static string? InterfacesSection(string spec)
    {
        var lines = spec.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => HeadingLevel(l) == 2 && System.Text.RegularExpressions.Regex.IsMatch(l.TrimEnd(), @"^##\s+6\."));
        if (start < 0) return null;
        var end = start + 1;
        while (end < lines.Length && (HeadingLevel(lines[end]) is 0 || HeadingLevel(lines[end]) > 2)) end++;
        return string.Join('\n', lines[start..end]).Trim();
    }

    /// <summary>Everything in <paramref name="spec"/> before its "## 6." interfaces section, so a generic fallback
    /// excerpt never duplicates that section or bleeds in whatever comes after it (M.TIX-T656); the whole spec when
    /// there's no such section.</summary>
    private static string BeforeInterfaces(string spec)
    {
        var lines = spec.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => HeadingLevel(l) == 2 && System.Text.RegularExpressions.Regex.IsMatch(l.TrimEnd(), @"^##\s+6\."));
        return start < 0 ? spec : string.Join('\n', lines[..start]).Trim();
    }

    /// <summary>
    /// Every <c>requires</c> edge among <paramref name="id"/>'s whole part-of subtree (itself and every descendant, at
    /// any depth - tasks included, M.TIX-T636/R34), as "A requires B" lines, ID order: what the model must not design
    /// against, since the prompt hands it only the direct children, not the tasks underneath them.
    /// </summary>
    internal static IReadOnlyList<string> SubtreeRequiresOf(TicketsDb db, string id)
    {
        var graph = db.Graph();
        var subtree = new HashSet<string>(graph.Descendants(id).Select(n => n.Id), StringComparer.OrdinalIgnoreCase) { id };
        return [.. graph.Edges
            .Where(e => e.Kind == TicketsDb.RequiresKind && subtree.Contains(e.From) && subtree.Contains(e.To))
            .Select(e => $"{e.From} requires {e.To}")
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)];
    }

    internal static string? ReadOwnerTable(Workspace ws)
    {
        var path = Path.Combine(ws.Root, "docs", "ECOSYSTEM.md");
        return File.Exists(path) ? OwnerSection(File.ReadAllText(path)) : null;
    }

    internal static int HeadingLevel(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == '#') n++;
        return n > 0 && n < line.Length && line[n] == ' ' ? n : 0;
    }

    private static bool NamesId(string line, string id)
    {
        for (var i = line.IndexOf(id, StringComparison.OrdinalIgnoreCase); i >= 0; i = line.IndexOf(id, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var after = i + id.Length;
            if (after == line.Length || !char.IsDigit(line[after])) return true; // KYM-T2 doesn't match KYM-T21
        }
        return false;
    }

    internal static string Cap(string text, int chars) => text.Length <= chars ? text : text[..chars] + "\n[...cut at " + chars + " characters]";
}

/// <summary>Orders ticket IDs by code, then number, so T9 comes before T10.</summary>
internal sealed class TicketIdComparer : IComparer<string>
{
    public static readonly TicketIdComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        var (cx, nx) = Split(x ?? "");
        var (cy, ny) = Split(y ?? "");
        var c = string.Compare(cx, cy, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : nx.CompareTo(ny);
    }

    private static (string Code, long Number) Split(string id)
    {
        var t = id.LastIndexOf("-T", StringComparison.OrdinalIgnoreCase);
        return t >= 0 && long.TryParse(id[(t + 2)..], out var n) ? (id[..t], n) : (id, 0);
    }
}
