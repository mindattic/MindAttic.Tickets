using System.Text.Json;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>One new ticket a change files (M.TIX-T695): <see cref="Key"/> (p1, m1, ...) stands for its ID until it is filed;
/// <see cref="Parent"/> and <see cref="Requires"/> name existing IDs or other pieces' keys. <see cref="Kind"/> is
/// <c>work</c>, <c>gap</c> (answers a gap in the original logic) or <c>membrane</c> (joins a container's parts).</summary>
public sealed record ChangePiece(string Key, string Level, string Kind, string? Name, string Summary, string? Parent,
    IReadOnlyList<string> Requires, string Reason);

/// <summary>A finished ticket the change invalidates, reopened under its own ID with the reason.</summary>
public sealed record ChangeReopen(string Id, string Reason);

/// <summary>
/// The model's placement and decomposition of one change, validated (M.TIX-T701). <see cref="Placement"/> is fits,
/// conflict or new-scope. A conflict carries only <see cref="Question"/> and <see cref="ConflictsWith"/>: no piece, link,
/// reopen or SPEC line survives it (M.TIX-T698: a conflict is a question, never work).
/// </summary>
public sealed record ChangePlan(string Placement, string? Container, string Reason, string? Question, string? ConflictsWith,
    string? SpecLine, IReadOnlyList<ChangePiece> Pieces, IReadOnlyList<LinkProposal> Links, IReadOnlyList<ChangeReopen> Reopens,
    IReadOnlyList<string> Dropped)
{
    public const string Fits = "fits", Conflict = "conflict", NewScope = "new-scope";
    public const string WorkKind = "work", GapKind = "gap", MembraneKind = Membranes.Label;

    public bool IsConflict => Placement == Conflict;

    public ChangePiece? Piece(string key) => Pieces.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Parses <c>tickets change</c>'s reply (M.TIX-T701). Deterministic: the same reply and tree always give the same plan, and
/// nothing reaches the database that names a ticket outside the repo's shown tree or a piece that was dropped. Shares
/// <see cref="PlanResponses"/>' JSON and naming helpers.
/// </summary>
public static class ChangeResponses
{
    private static readonly string[] Levels = [TicketsDb.LevelEpic, TicketsDb.LevelFeature, TicketsDb.LevelStory, TicketsDb.LevelTask];

    /// <summary>A level's depth: epic 0 ... task 3; -1 when unknown.</summary>
    public static int Depth(string? level) => level is null ? -1 : Array.FindIndex(Levels, l => l.Equals(level, StringComparison.OrdinalIgnoreCase));

    public static ChangePlan Parse(string reply, ChangeContext context)
    {
        var text = PlanResponses.StripFences(reply);
        int open = text.IndexOf('{'), close = text.LastIndexOf('}');
        if (open < 0 || close < open) throw new InvalidOperationException("The model's reply has no JSON object.");
        using var doc = JsonDocument.Parse(text[open..(close + 1)]);
        var root = doc.RootElement;
        var known = context.Known;
        var dropped = new List<string>();

        var placement = PlanResponses.Str(root, "placement").ToLowerInvariant();
        if (placement is not (ChangePlan.Fits or ChangePlan.Conflict or ChangePlan.NewScope))
            throw new InvalidOperationException($"The model gave no placement (fits, conflict or new-scope); it said '{placement}'.");
        var reason = PlanResponses.OneLine(PlanResponses.Str(root, "reason"));
        var containerText = PlanResponses.Str(root, "container");
        string? container = known.TryGetValue(containerText, out var c) ? c.Id : null;
        if (containerText.Length > 0 && !containerText.Equals("null", StringComparison.OrdinalIgnoreCase) && container is null)
            dropped.Add($"container {containerText}: not in {context.Repo}'s open tree");

        if (placement == ChangePlan.Conflict)
        {
            var question = PlanResponses.OneLine(PlanResponses.Str(root, "question"));
            if (question.Length == 0) throw new InvalidOperationException("The model called the change a conflict but asked no question.");
            if (PlanResponses.Array(root, "pieces").Any() || PlanResponses.Array(root, "links").Any() || PlanResponses.Array(root, "reopen").Any())
                dropped.Add("a conflict files no work: its pieces, links and reopens were set aside until the Visionary answers");
            return new(placement, container, reason, question, PlanResponses.OneLine(PlanResponses.Str(root, "conflicts_with")), null, [], [], [], dropped);
        }
        if (placement == ChangePlan.Fits && container is null)
            throw new InvalidOperationException("The model said the change fits but named no container in the open tree; rerun, or pass the container in the request.");
        if (container is not null && !known[container].IsOpen)
            throw new InvalidOperationException($"The model placed the change under {container}, which is {known[container].Status}; a change goes under open work.");

        var pieces = Pieces(root, known, dropped, container);
        var keys = pieces.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Resolves(string x) => known.ContainsKey(x) || keys.Contains(x);
        string Canon(string x) => known.TryGetValue(x, out var t) ? t.Id : pieces.First(p => p.Key.Equals(x, StringComparison.OrdinalIgnoreCase)).Key;

        var links = new List<LinkProposal>();
        foreach (var l in PlanResponses.Array(root, "links"))
        {
            string from = PlanResponses.Str(l, "from"), requires = PlanResponses.Str(l, "requires"), why = PlanResponses.OneLine(PlanResponses.Str(l, "reason"));
            if (!Resolves(from) || !Resolves(requires)) dropped.Add($"link {from} requires {requires}: names something outside the tree and the pieces");
            else if (from.Equals(requires, StringComparison.OrdinalIgnoreCase)) dropped.Add($"link {from} requires itself");
            // Finished work never waits on new work unless the change reopens it.
            else if (known.TryGetValue(from, out var done) && !done.IsOpen
                     && !PlanResponses.Array(root, "reopen").Any(r => PlanResponses.Str(r, "id").Equals(done.Id, StringComparison.OrdinalIgnoreCase)))
                dropped.Add($"link {done.Id} requires {requires}: {done.Id} is {done.Status} and the change doesn't reopen it");
            else if (links.Any(x => x.From.Equals(Canon(from), StringComparison.OrdinalIgnoreCase) && x.Requires.Equals(Canon(requires), StringComparison.OrdinalIgnoreCase))) continue;
            // A piece's own requires already carries this edge (models often say it twice): one edge, shown once.
            else if (pieces.FirstOrDefault(p => p.Key.Equals(from, StringComparison.OrdinalIgnoreCase)) is { } owner
                     && owner.Requires.Contains(Canon(requires), StringComparer.OrdinalIgnoreCase)) continue;
            else links.Add(new(Canon(from), Canon(requires), why));
        }

        var reopens = new List<ChangeReopen>();
        foreach (var r in PlanResponses.Array(root, "reopen"))
        {
            string id = PlanResponses.Str(r, "id"), why = PlanResponses.OneLine(PlanResponses.Str(r, "reason"));
            if (!known.TryGetValue(id, out var t)) dropped.Add($"reopen {id}: not in the tree shown");
            else if (t.IsOpen) dropped.Add($"reopen {t.Id}: it is still open");
            else if (why.Length == 0) dropped.Add($"reopen {t.Id}: no reason given");
            else if (!reopens.Any(x => x.Id.Equals(t.Id, StringComparison.OrdinalIgnoreCase))) reopens.Add(new(t.Id, why));
        }

        var spec = placement == ChangePlan.NewScope ? PlanResponses.OneLine(PlanResponses.Str(root, "spec_line")) : null;
        if (placement == ChangePlan.NewScope && string.IsNullOrEmpty(spec))
            spec = pieces.FirstOrDefault() is { } top ? $"{top.Summary} (added by tickets change)" : null;
        return new(placement, container, reason, null, null, spec, pieces, links, reopens, dropped);
    }

    /// <summary>The pieces, each checked: a unique key, a real level, a parent that resolves (an open ticket in the tree
    /// or another surviving piece) and sits a level above it, and requires that resolve (unknown ones are dropped from
    /// the piece, not the piece). Dropping a piece drops the pieces under it, until nothing more falls.</summary>
    private static List<ChangePiece> Pieces(JsonElement root, IReadOnlyDictionary<string, PlanTicket> known, List<string> dropped, string? container)
    {
        var raw = new List<ChangePiece>();
        foreach (var p in PlanResponses.Array(root, "pieces"))
        {
            var key = PlanResponses.Str(p, "key");
            var level = PlanResponses.Str(p, "level").ToLowerInvariant();
            var kind = PlanResponses.Str(p, "kind").ToLowerInvariant() is ChangePlan.GapKind ? ChangePlan.GapKind : ChangePlan.WorkKind;
            var summary = PlanResponses.OneLine(PlanResponses.Str(p, "summary"));
            var parent = PlanResponses.Str(p, "parent") is { Length: > 0 } pa && !pa.Equals("null", StringComparison.OrdinalIgnoreCase) ? pa : null;
            var requires = PlanResponses.Array(p, "requires").Select(r => r.ValueKind == JsonValueKind.String ? (r.GetString() ?? "").Trim() : "")
                .Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (key.Length == 0 || known.ContainsKey(key) || raw.Any(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) { dropped.Add($"piece '{summary}': missing or repeated key '{key}'"); continue; }
            if (Depth(level) < 0) { dropped.Add($"piece {key}: unknown level '{level}'"); continue; }
            if (summary.Length == 0) { dropped.Add($"piece {key}: no summary"); continue; }
            raw.Add(new(key, level, kind, PlanResponses.StoryName(PlanResponses.Str(p, "name"), summary), summary, parent, requires,
                PlanResponses.OneLine(PlanResponses.Str(p, "reason"))));
        }

        var alive = raw.ToList();
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var p in alive.ToList())
            {
                string? why = null;
                if (p.Parent is null) { if (p.Level != TicketsDb.LevelEpic) why = "only a new epic may have no parent"; }
                else if (known.TryGetValue(p.Parent, out var t))
                {
                    // A finished parent stays finished (only a reopen undoes it): a piece the model hung under a closed
                    // story is re-seated under the open container the change was placed in, when its level fits there
                    // (the joined run on MindAttic.Tickets lost every piece to this, M.TIX-T706).
                    if (!t.IsOpen && container is not null && known.TryGetValue(container, out var home) && home.IsOpen
                        && (Depth(home.Level) < 0 || Depth(p.Level) > Depth(home.Level)))
                    {
                        dropped.Add($"piece {p.Key}: re-seated from the {t.Status} {t.Id} under the open {home.Id}");
                        alive[alive.IndexOf(p)] = p with { Parent = home.Id };
                        changed = true;
                        continue;
                    }
                    if (!t.IsOpen) why = $"its parent {t.Id} is {t.Status}";
                    else if (Depth(t.Level) >= 0 && Depth(p.Level) <= Depth(t.Level)) why = $"a {p.Level} can't sit under the {t.Level} {t.Id}";
                }
                else if (alive.FirstOrDefault(x => x.Key.Equals(p.Parent, StringComparison.OrdinalIgnoreCase)) is { } k)
                {
                    if (Depth(p.Level) <= Depth(k.Level)) why = $"a {p.Level} can't sit under the {k.Level} {k.Key}";
                }
                else why = $"its parent {p.Parent} is neither in the tree nor a surviving piece";
                if (why is null) continue;
                dropped.Add($"piece {p.Key} '{p.Summary}': {why}");
                alive.Remove(p);
                changed = true;
            }
        }

        var keys = alive.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. alive.Select(p =>
        {
            var bad = p.Requires.Where(r => !known.ContainsKey(r) && !keys.Contains(r)).ToList();
            foreach (var b in bad) dropped.Add($"piece {p.Key} requires {b}: outside the tree and the pieces");
            var parent = p.Parent is not null && known.TryGetValue(p.Parent, out var pt) ? pt.Id : p.Parent;
            return p with
            {
                Parent = parent,
                Requires = [.. p.Requires.Except(bad, StringComparer.OrdinalIgnoreCase)
                    .Where(r => !r.Equals(p.Key, StringComparison.OrdinalIgnoreCase))
                    .Select(r => known.TryGetValue(r, out var t) ? t.Id : r)],
            };
        })];
    }
}
