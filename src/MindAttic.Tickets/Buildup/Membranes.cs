using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Buildup;

/// <summary>An open feature or epic with two or more parts and no <c>membrane</c> child.</summary>
public sealed record MissingMembrane(PlanTicket Container, IReadOnlyList<PlanTicket> Parts)
{
    public IReadOnlyList<PlanTicket> OpenParts => [.. Parts.Where(p => p.IsOpen)];

    /// <summary>What the membrane joins: features under an epic, stories under a feature.</summary>
    public string Joins => Container.Level == TicketsDb.LevelEpic ? "features" : "stories";

    public string Name => $"{Container.Title} works as one";

    public string Summary => $"{Container.Title} works as one: wire its {Joins} together and prove the {Container.Level}'s acceptance end to end";
}

/// <summary>
/// The connective tissue a repo's plan is missing (M.TIX-T551). A membrane is the one story under a container that makes
/// its parts work as one: it wires the siblings together (shared state, events, data handed from one to the next, a single
/// flow through them) and proves the container's own acceptance end to end. It <c>requires</c> every sibling, so it is the
/// last leaf of its container, which closes when it does. A feature membrane joins stories; an epic membrane joins
/// features and requires their membranes.
/// </summary>
public static class Membranes
{
    public const string Label = "membrane";

    /// <summary>The epic's own wrap-up feature (docs/SPEC.md's "Polish and release ..."): it isn't one of the things the
    /// membrane joins, so it never counts as a part - its own docs story requires the membrane instead (M.TIX-T681).</summary>
    private const string PolishPrefix = "Polish and release";

    private static bool IsPolish(PlanTicket t) => t.Title.StartsWith(PolishPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every open feature or epic in <paramref name="tickets"/> with two or more OPEN parts and no membrane.</summary>
    public static IReadOnlyList<MissingMembrane> Missing(IReadOnlyList<PlanTicket> tickets)
    {
        var kids = tickets.Where(t => t.Parent is not null && t.Status != TicketRules.WontDo && !IsPolish(t))
            .ToLookup(t => t.Parent!, StringComparer.OrdinalIgnoreCase);
        return [.. tickets
            .Where(c => c.IsOpen && c.Level is TicketsDb.LevelFeature or TicketsDb.LevelEpic)
            .Select(c => new MissingMembrane(c, [.. kids[c.Id]]))
            .Where(m => m.OpenParts.Count >= 2 && !m.Parts.Any(p => p.HasLabel(Label)))];
    }
}
