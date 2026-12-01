using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// The membrane pass for a change (M.TIX-T699, M.TIX-T703): the tissue a change creates between new and existing parts.
/// The plan as it would stand after the change (the shown tree plus the new pieces) goes through
/// <see cref="Membranes.Missing"/>, the same rule <c>tickets membranes</c> applies, so the rule lives in one place. Only
/// containers the change touches (a piece's parent) are considered:
/// <list type="bullet">
/// <item>one left with two or more open parts and no membrane gets a membrane piece requiring every open part;</item>
/// <item>one whose membrane is still open: that membrane now also requires each new part;</item>
/// <item>one whose membrane already closed: the change invalidates the join, so the membrane is reopened with the reason,
/// and requires the new parts.</item>
/// </list>
/// </summary>
public static class ChangeDecompose
{
    public static ChangePlan WithMembranes(ChangePlan plan, ChangeContext context)
    {
        if (plan.IsConflict || plan.Pieces.Count == 0) return plan;
        var repo = context.Repo;
        var proposed = plan.Pieces.Select(p => new PlanTicket(repo, p.Key, p.Name, TicketRules.Open, p.Summary, "",
            ["level:" + p.Level], p.Level, p.Parent)).ToList();
        var after = context.Known.Values.Concat(proposed).ToList();
        var touched = plan.Pieces.Where(p => p.Parent is not null).Select(p => p.Parent!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pieces = plan.Pieces.ToList();
        var links = plan.Links.ToList();
        var reopens = plan.Reopens.ToList();
        var n = 0;
        foreach (var m in Membranes.Missing(after, id => Membranes.SpecNumber(context.Spec, id)).Where(m => touched.Contains(m.Container.Id)))
        {
            string key;
            do key = "m" + ++n; while (pieces.Any(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)));
            pieces.Add(new ChangePiece(key, TicketsDb.LevelStory, ChangePlan.MembraneKind, m.Name, m.Summary, m.Container.Id,
                [.. m.OpenParts.Select(p => p.Id)],
                $"the membranes rule: {m.OpenParts.Count} open parts under {m.Container.Id} and no membrane"));
        }

        foreach (var container in touched)
        {
            var newParts = plan.Pieces.Where(p => container.Equals(p.Parent, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList();
            foreach (var membrane in context.Known.Values.Where(t => container.Equals(t.Parent, StringComparison.OrdinalIgnoreCase)
                         && t.HasLabel(Membranes.Label) && t.Status != TicketRules.WontDo))
            {
                if (!membrane.IsOpen && !reopens.Any(r => r.Id.Equals(membrane.Id, StringComparison.OrdinalIgnoreCase)))
                    reopens.Add(new ChangeReopen(membrane.Id, $"the change adds {string.Join(", ", newParts)} under {container}, which this membrane must now join"));
                foreach (var part in newParts.Where(p => !links.Any(l => l.From.Equals(membrane.Id, StringComparison.OrdinalIgnoreCase) && l.Requires.Equals(p, StringComparison.OrdinalIgnoreCase))))
                    links.Add(new LinkProposal(membrane.Id, part, $"a membrane requires every part of {container}"));
            }
        }
        return plan with { Pieces = pieces, Links = links, Reopens = reopens };
    }
}
