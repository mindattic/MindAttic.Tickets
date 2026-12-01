using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>RolledUpRequires sees the whole part-of subtree, not just direct children (M.TIX-T611).</summary>
public sealed class TicketGraphTests
{
    private static (string, Ticket) T(string repo, string id) => (repo, new Ticket(id, "2026-10-01", "feature", "open", id.ToLowerInvariant(), "—"));
    private static Link L(string from, string kind, string to) => new(from, to, kind, null);

    [Test]
    public void A_requires_link_between_descendants_rolls_up_to_their_part_of_parents()
    {
        var graph = TicketGraph.Build(
            [T("A", "A-S1"), T("A", "A-S2"), T("A", "A-T1"), T("A", "A-T2")],
            [
                L("A-T1", "part-of", "A-S1"), L("A-T2", "part-of", "A-S2"),
                L("A-T1", "requires", "A-T2"), // a task of S1 requires a task of S2
            ]);

        Assert.That(graph.RolledUpRequires("A-S1", "A-S2"), Is.True);
        Assert.That(graph.RolledUpRequires("A-S2", "A-S1"), Is.False, "requires is directed");
    }

    [Test]
    public void A_direct_requires_link_between_the_parents_themselves_also_counts()
    {
        var graph = TicketGraph.Build([T("A", "A-S1"), T("A", "A-S2")], [L("A-S1", "requires", "A-S2")]);
        Assert.That(graph.RolledUpRequires("A-S1", "A-S2"), Is.True);
    }

    [Test]
    public void Unrelated_siblings_are_not_rolled_up()
    {
        var graph = TicketGraph.Build(
            [T("A", "A-S1"), T("A", "A-S2"), T("A", "A-T1"), T("A", "A-T2")],
            [L("A-T1", "part-of", "A-S1"), L("A-T2", "part-of", "A-S2")]);
        Assert.That(graph.RolledUpRequires("A-S1", "A-S2"), Is.False);
    }
}
