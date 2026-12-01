namespace MindAttic.Tickets.Buildup;

/// <summary>One node of a subtree whose build waves are worked out: its ID, its part-of parent (null at the top), whether
/// it is still open, and what it requires.</summary>
public sealed record WaveNode(string Id, string? Parent, bool IsOpen, IReadOnlyList<string> Requires);

/// <summary>The build waves of one subtree: wave 0 waits on nothing open; each later wave waits only on earlier ones.
/// <see cref="Cycle"/> holds leaves caught in a requires cycle (never schedulable until it is broken).</summary>
public sealed record Waves(IReadOnlyList<IReadOnlyList<string>> Layers, IReadOnlyList<string> Cycle)
{
    /// <summary>The wave each leaf sits in (cycle members get -1).</summary>
    public IReadOnlyDictionary<string, int> WaveOf()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Layers.Count; i++) foreach (var id in Layers[i]) d[id] = i;
        foreach (var id in Cycle) d[id] = -1;
        return d;
    }
}

/// <summary>
/// The build order a change restamps (M.TIX-T699, M.TIX-T704): one container's open leaves layered into waves by their
/// <c>requires</c> links, so the plan diff can show the order before and after a change. A prerequisite that is a
/// container counts as its open leaves (as build-up's waterfall reads it); one outside the subtree, or closed, is not
/// waited on here (it is the cross-container order's business). Pure and deterministic: IDs order each wave.
/// Kept small and general so the workspace waterfall (M.TIX-T532) can layer with it too.
/// </summary>
public static class ChangeWaves
{
    public static Waves Of(IReadOnlyList<WaveNode> nodes, IComparer<string>? order = null)
    {
        order ??= StringComparer.OrdinalIgnoreCase;
        var byId = nodes.GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var kids = nodes.Where(n => n.Parent is not null).ToLookup(n => n.Parent!, StringComparer.OrdinalIgnoreCase);
        bool IsLeaf(WaveNode n) => n.IsOpen && !kids[n.Id].Any(k => k.IsOpen);

        IEnumerable<string> OpenLeavesUnder(string id)
        {
            if (!byId.TryGetValue(id, out var n) || !n.IsOpen) yield break;
            if (IsLeaf(n)) { yield return n.Id; yield break; }
            foreach (var k in kids[id]) foreach (var x in OpenLeavesUnder(k.Id)) yield return x;
        }

        // What a node waits on: its own requires and every ancestor's (a parent's prerequisite holds its children back too).
        IEnumerable<string> Waits(WaveNode n)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var x = n; x is not null && seen.Add(x.Id); x = x.Parent is not null && byId.TryGetValue(x.Parent, out var p) ? p : null)
                foreach (var r in x.Requires) yield return r;
        }

        var leaves = nodes.Where(IsLeaf).Select(n => n.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var waits = leaves.ToDictionary(id => id,
            id => Waits(byId[id]).SelectMany(OpenLeavesUnder).Where(x => !x.Equals(id, StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

        var layers = new List<IReadOnlyList<string>>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (placed.Count < leaves.Count)
        {
            var next = leaves.Where(l => !placed.Contains(l) && waits[l].All(placed.Contains)).OrderBy(x => x, order).ToList();
            if (next.Count == 0) break;
            layers.Add(next);
            placed.UnionWith(next);
        }
        return new(layers, [.. leaves.Where(l => !placed.Contains(l)).OrderBy(x => x, order)]);
    }

    /// <summary>One line per wave ("wave 0: A, B"), then the cycle when there is one.</summary>
    public static IReadOnlyList<string> Lines(Waves w)
    {
        var lines = w.Layers.Select((l, i) => $"wave {i}: {string.Join(", ", l)}").ToList();
        if (w.Cycle.Count > 0) lines.Add($"cycle (never ready until broken): {string.Join(", ", w.Cycle)}");
        if (lines.Count == 0) lines.Add("(no open leaves)");
        return lines;
    }
}
