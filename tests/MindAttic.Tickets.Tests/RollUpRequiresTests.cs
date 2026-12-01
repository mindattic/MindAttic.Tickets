using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A container rolls up only once its children are done and every ticket it itself requires is closed
/// (M.TIX-T676).</summary>
public sealed class RollUpRequiresTests
{
    private string root = "";
    private TicketsDb db = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-rollup-requires-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(alpha, ".git"));
        Directory.CreateDirectory(Path.Combine(alpha, "docs"));
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | feature | open | a feature | — |\n| AL-T2 | 2026-10-02 | feature | open | its only story | — |\n" +
            "| AL-T3 | 2026-10-03 | feature | open | what the feature requires | — |\n");
        db = TicketsDb.Open(Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db"));
        db.Import([new Repo("Alpha", alpha)]);
        db.SetLevel("AL-T1", TicketsDb.LevelFeature);
        db.SetLevel("AL-T2", TicketsDb.LevelStory);
        db.SetLevel("AL-T3", TicketsDb.LevelStory);
        db.AddLink("AL-T2", "AL-T1", "part-of");
        db.AddLink("AL-T1", "AL-T3", "requires");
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
    public void A_container_stays_open_while_its_own_requires_is_still_open()
    {
        var (closed, withheld) = db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EqualTo(new[] { "AL-T2" }));
        Assert.That(withheld.Select(w => w.Id), Is.EqualTo(new[] { "AL-T1" }));
        Assert.That(Status("AL-T1"), Is.EqualTo(TicketRules.Open));
    }

    [Test]
    public void A_container_rolls_up_once_its_own_requires_closes_too()
    {
        db.CloseTree("AL-T3", TicketRules.Closed, "abc123");
        var (closed, withheld) = db.CloseTree("AL-T2", TicketRules.Closed, "abc123");
        Assert.That(closed.Select(t => t.Id), Is.EquivalentTo(new[] { "AL-T2", "AL-T1" }));
        Assert.That(withheld, Is.Empty);
        Assert.That(Status("AL-T1"), Is.EqualTo(TicketRules.Closed));
    }
}
