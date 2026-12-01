using MindAttic.Tickets.Buildup;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// The build order a change restamps (M.TIX-T699, M.TIX-T704): the affected container's open leaves in waves
/// (<see cref="ChangeWaves"/>) before the change and after it, so the plan diff shows what moved. The root is the
/// container the change was placed under, else the existing parent of its first piece; a wholly new epic has no "before".
/// On --apply the new pieces take the root's priority (the restamp), so the queue's existing order (priority, then graph
/// weight, then requires) places them among their siblings rather than at the default 0 band.
/// </summary>
public static class ChangeOrder
{
    public static string? Root(ChangePlan plan, ChangeContext context) =>
        plan.Container ?? plan.Pieces.Select(p => p.Parent).FirstOrDefault(p => p is not null && context.Known.ContainsKey(p));

    public static (Waves Before, Waves After) Of(ChangePlan plan, ChangeContext context)
    {
        var root = Root(plan, context);
        var reopened = plan.Reopens.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var subtree = root is null ? [] : Subtree(context, root);

        WaveNode Existing(PlanTicket t, bool after) => new(t.Id, t.Id.Equals(root, StringComparison.OrdinalIgnoreCase) ? null : t.Parent,
            t.IsOpen || (after && reopened.Contains(t.Id)),
            [.. context.Requires.GetValueOrDefault(t.Id) ?? [], .. after ? plan.Links.Where(l => l.From.Equals(t.Id, StringComparison.OrdinalIgnoreCase)).Select(l => l.Requires) : []]);

        var before = subtree.Select(t => Existing(t, after: false)).ToList();
        var after = subtree.Select(t => Existing(t, after: true))
            .Concat(plan.Pieces.Select(p => new WaveNode(p.Key, p.Parent, true,
                [.. p.Requires, .. plan.Links.Where(l => l.From.Equals(p.Key, StringComparison.OrdinalIgnoreCase)).Select(l => l.Requires)])))
            .ToList();
        return (ChangeWaves.Of(before, TicketIdComparer.Instance), ChangeWaves.Of(after, TicketIdComparer.Instance));
    }

    private static List<PlanTicket> Subtree(ChangeContext context, string root)
    {
        var kids = context.Known.Values.Where(t => t.Parent is not null).ToLookup(t => t.Parent!, StringComparer.OrdinalIgnoreCase);
        var found = new List<PlanTicket>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new Queue<string>([root]);
        while (next.TryDequeue(out var id))
        {
            if (!seen.Add(id) || !context.Known.TryGetValue(id, out var t)) continue;
            found.Add(t);
            foreach (var k in kids[id]) next.Enqueue(k.Id);
        }
        return found;
    }
}
