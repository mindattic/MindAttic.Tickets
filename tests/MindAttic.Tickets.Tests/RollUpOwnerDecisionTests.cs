using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A roll-up stops at a container `tickets plan check` flags, or one carrying the owner-decision label
/// (M.TIX-T668).</summary>
public sealed class RollUpOwnerDecisionTests
{
    private string root = "";
    private TicketsDb db = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-rollup-owner-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(alpha, ".git"));
        Directory.CreateDirectory(Path.Combine(alpha, "docs"));
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | epic | open | an epic | — |\n| AL-T2 | 2026-10-02 | feature | open | its only feature | — |\n");
        db = TicketsDb.Open(Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db"));
        db.Import([new Repo("Alpha", alpha)]);
        db.SetLevel("AL-T1", TicketsDb.LevelEpic);
        db.SetLevel("AL-T2", TicketsDb.LevelFeature);
        db.AddLink("AL-T2", "AL-T1", "part-of");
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
    public void A_single_feature_epic_stays_open_for_the_owner()
    {
        var (closed, withheld) = db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EqualTo(new[] { "AL-T2" }));
        Assert.That(withheld.Select(w => w.Id), Is.EqualTo(new[] { "AL-T1" }));
        Assert.That(Status("AL-T1"), Is.EqualTo(TicketRules.Open));
    }

    [Test]
    public void An_owner_decision_label_holds_a_container_open_even_with_several_parts()
    {
        var alpha = Path.Combine(root, "Alpha");
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | epic | open | an epic | — |\n| AL-T2 | 2026-10-02 | feature | open | its only feature | — |\n" +
            "| AL-T3 | 2026-10-03 | feature | open | a second feature | — |\n");
        db.Import([new Repo("Alpha", alpha)]);
        db.SetLevel("AL-T3", TicketsDb.LevelFeature);
        db.AddLink("AL-T3", "AL-T1", "part-of");
        db.AddLabels("AL-T1", [TicketsDb.OwnerDecisionLabel]);
        db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        var (closed, withheld) = db.CloseTree("AL-T3", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EqualTo(new[] { "AL-T3" }));
        Assert.That(withheld.Select(w => w.Id), Is.EqualTo(new[] { "AL-T1" }));
        Assert.That(Status("AL-T1"), Is.EqualTo(TicketRules.Open));
    }
}
