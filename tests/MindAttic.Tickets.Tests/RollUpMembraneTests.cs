using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A feature or epic with two or more parts never rolls up closed without a membrane among them (M.TIX-T630).</summary>
public sealed class RollUpMembraneTests
{
    private string root = "";
    private TicketsDb db = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-rollup-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(alpha, ".git"));
        Directory.CreateDirectory(Path.Combine(alpha, "docs"));
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | feature | open | a feature | — |\n| AL-T2 | 2026-10-02 | feature | open | first story | — |\n" +
            "| AL-T3 | 2026-10-03 | feature | open | second story | — |\n");
        db = TicketsDb.Open(Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db"));
        db.Import([new Repo("Alpha", alpha)]);
        db.SetLevel("AL-T1", TicketsDb.LevelFeature);
        db.SetLevel("AL-T2", TicketsDb.LevelStory);
        db.SetLevel("AL-T3", TicketsDb.LevelStory);
        db.AddLink("AL-T2", "AL-T1", "part-of");
        // AL-T3 joins AL-T1 only in the two-part tests, so the single-part test keeps AL-T1 at one part.
    }

    [TearDown]
    public void TearDown()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private string Status(string id) => db.Ticket(id)!.Value.Ticket.Status;

    [Test]
    public void A_feature_with_two_parts_stays_open_without_a_membrane()
    {
        db.AddLink("AL-T3", "AL-T1", "part-of");
        db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        var (closed, withheld) = db.CloseTree("AL-T3", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EqualTo(new[] { "AL-T3" }));
        Assert.That(withheld.Select(w => w.Id), Is.EqualTo(new[] { "AL-T1" }));
        Assert.That(Status("AL-T1"), Is.EqualTo(TicketRules.Open));
    }

    [Test]
    public void A_feature_rolls_up_once_a_membrane_part_closes()
    {
        db.AddLink("AL-T3", "AL-T1", "part-of");
        db.AddLabels("AL-T3", [Membranes.Label]);
        db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        var (closed, withheld) = db.CloseTree("AL-T3", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EquivalentTo(new[] { "AL-T3", "AL-T1" }));
        Assert.That(withheld, Is.Empty);
        Assert.That(Status("AL-T1"), Is.EqualTo(TicketRules.Closed));
    }

    [Test]
    public void A_single_part_container_rolls_up_with_no_membrane_needed()
    {
        var (closed, withheld) = db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EquivalentTo(new[] { "AL-T2", "AL-T1" }));
        Assert.That(withheld, Is.Empty);
    }
}
