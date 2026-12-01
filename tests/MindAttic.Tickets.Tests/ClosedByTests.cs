using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>Every ticket version records who closed it: the session or login ticket_work had working it, or the owner
/// when nobody was (M.TIX-T618).</summary>
public sealed class ClosedByTests
{
    private string root = "";
    private TicketsDb db = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-closedby-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(alpha, ".git"));
        Directory.CreateDirectory(Path.Combine(alpha, "docs"));
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | fix | open | one | — |\n");
        db = TicketsDb.Open(Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db"));
        db.Import([new Repo("Alpha", alpha)]);
    }

    [TearDown]
    public void TearDown()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    [Test]
    public void A_close_with_nobody_recorded_working_it_is_closed_by_the_owner()
    {
        db.CloseTree("AL-T1", TicketRules.Closed, "abc123");
        Assert.That(db.Versions("AL-T1").Last().ClosedBy, Is.EqualTo(TicketsDb.OwnerCloser));
    }

    [Test]
    public void A_close_while_a_session_was_recorded_working_it_is_closed_by_that_session()
    {
        db.SetWorking("AL-T1", null, "sess-123");
        db.CloseTree("AL-T1", TicketRules.Closed, "abc123");
        Assert.That(db.Versions("AL-T1").Last().ClosedBy, Is.EqualTo("sess-123"));
    }

    [Test]
    public void A_close_while_only_a_login_was_recorded_working_it_is_closed_by_that_login()
    {
        db.SetWorking("AL-T1", "agent@mindattic.com", null);
        db.CloseTree("AL-T1", TicketRules.Closed, "abc123");
        Assert.That(db.Versions("AL-T1").Last().ClosedBy, Is.EqualTo("agent@mindattic.com"));
    }

    [Test]
    public void An_open_versions_ClosedBy_is_null()
    {
        var versions = db.Versions("AL-T1");
        Assert.That(versions.Last().ClosedBy, Is.Null);
    }

    [Test]
    public void A_close_by_an_agent_with_a_full_identity_names_its_role_subagent_and_model()
    {
        db.SetWorking("AL-T1", null, "sess-123", role: "implementer", subagent: "3", model: "claude-sonnet-5-5");
        Assert.That(db.Work("AL-T1").Identity, Is.EqualTo("implementer #3 (claude-sonnet-5-5) sess-123"));

        db.CloseTree("AL-T1", TicketRules.Closed, "abc123");

        Assert.That(db.Versions("AL-T1").Last().ClosedBy, Is.EqualTo("implementer #3 (claude-sonnet-5-5) sess-123"));
    }

    [Test]
    public void A_role_with_no_subagent_id_still_names_the_role()
    {
        db.SetWorking("AL-T1", null, "sess-123", role: "coordinator");
        Assert.That(db.Work("AL-T1").Identity, Is.EqualTo("coordinator sess-123"));
    }
}
