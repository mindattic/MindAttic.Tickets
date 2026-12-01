using System.Text;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// Everything <c>tickets change</c> hands the model about one Visionary request (M.TIX-T695, M.TIX-T701): the request,
/// the vision (docs/ECOSYSTEM.md §1), the repo's docs/SPEC.md and §6, the platform owner table, and the repo's open tree as
/// an indented outline (open tickets, plus the closed children of open containers, so finished work a change invalidates
/// can be named). Gathered deterministically (tree order, IDs ordered) so the same plan always builds the same prompt.
/// The SPEC, owner table and §6 are read by <see cref="PlanContext"/>'s own readers, not copies of them.
/// </summary>
public sealed record ChangeContext(string Request, string Repo, string? Vision, string? Spec, string? Interfaces, string? OwnerTable,
    string Outline, IReadOnlyDictionary<string, PlanTicket> Known, IReadOnlyDictionary<string, IReadOnlyList<string>> Requires)
{
    public IReadOnlySet<string> KnownIds => new HashSet<string>(Known.Keys, StringComparer.OrdinalIgnoreCase);

    public static ChangeContext For(TicketsDb db, Workspace ws, string repo, string request, int specChars, int outlineChars)
    {
        var name = ws.Find(repo)?.Name ?? throw new InvalidOperationException($"No repo named '{repo}' under {ws.Root}.");
        var all = PlanTicket.Load(db, name);
        var graph = db.Graph();
        var open = all.Where(t => t.IsOpen).Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Open tickets, and closed ones directly under an open container (finished work a change may invalidate).
        var shown = all.Where(t => t.IsOpen || (t.Parent is not null && open.Contains(t.Parent)))
            .ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var requires = shown.Keys.ToDictionary(id => id,
            id => (IReadOnlyList<string>)[.. graph.Prerequisites(id).Select(n => n.Id).OrderBy(x => x, TicketIdComparer.Instance)],
            StringComparer.OrdinalIgnoreCase);

        var spec = PlanContext.ReadSpec(ws, name);
        var ecosystem = Path.Combine(ws.Root, "docs", "ECOSYSTEM.md");
        var vision = File.Exists(ecosystem) ? VisionSection(File.ReadAllText(ecosystem)) : null;
        return new(request.Trim(), name, vision, spec is null ? null : PlanContext.Cap(spec, specChars),
            spec is null ? null : PlanContext.InterfacesSection(spec), PlanContext.ReadOwnerTable(ws),
            PlanContext.Cap(OutlineOf(shown, requires), outlineChars), shown, requires);
    }

    /// <summary>docs/ECOSYSTEM.md's vision: the first heading that says "vision", up to the next heading at its level or above.</summary>
    internal static string? VisionSection(string ecosystem)
    {
        var lines = ecosystem.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => PlanContext.HeadingLevel(l) > 0 && l.Contains("vision", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return null;
        var level = PlanContext.HeadingLevel(lines[start]);
        var end = start + 1;
        while (end < lines.Length && (PlanContext.HeadingLevel(lines[end]) is 0 || PlanContext.HeadingLevel(lines[end]) > level)) end++;
        return string.Join('\n', lines[start..end]).Trim();
    }

    /// <summary>The tree as an indented list: roots (no parent among the shown tickets) first, each followed by its
    /// children, IDs in order. One line each: ID, level, status, title, and what it requires.</summary>
    internal static string OutlineOf(IReadOnlyDictionary<string, PlanTicket> shown, IReadOnlyDictionary<string, IReadOnlyList<string>> requires)
    {
        var kids = shown.Values.Where(t => t.Parent is not null && shown.ContainsKey(t.Parent))
            .ToLookup(t => t.Parent!, StringComparer.OrdinalIgnoreCase);
        var roots = shown.Values.Where(t => t.Parent is null || !shown.ContainsKey(t.Parent)).OrderBy(t => t.Id, TicketIdComparer.Instance);
        var b = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(PlanTicket t, int depth)
        {
            if (!seen.Add(t.Id)) return;
            b.Append(new string(' ', depth * 2)).Append("- ").Append(t.Id).Append(" [").Append(t.Level ?? "no level").Append(", ").Append(t.Status);
            if (t.HasLabel(Membranes.Label)) b.Append(", membrane");
            b.Append("] ").Append(t.Title);
            if (requires.TryGetValue(t.Id, out var r) && r.Count > 0) b.Append(" (requires ").Append(string.Join(", ", r)).Append(')');
            b.AppendLine();
            foreach (var k in kids[t.Id].OrderBy(k => k.Id, TicketIdComparer.Instance)) Walk(k, depth + 1);
        }
        foreach (var r in roots) Walk(r, 0);
        return b.Length == 0 ? "(no open tickets)" : b.ToString().TrimEnd();
    }
}
