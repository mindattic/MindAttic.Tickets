using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Cli.Reasoning;
using MindAttic.Tickets.Data;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>The reason/gaps prompt carries the container's whole-subtree requires links and the repo's SPEC §6, not
/// just direct children's own requires (M.TIX-T636/R34).</summary>
public sealed class PlanContextSubtreeTests
{
    private string root = "";
    private TicketsDb db = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-plansubtree-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(alpha, ".git"));
        Directory.CreateDirectory(Path.Combine(alpha, "docs"));
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | feature | open | the feature | — |\n| AL-T2 | 2026-10-02 | feature | open | first story | — |\n" +
            "| AL-T3 | 2026-10-03 | feature | open | second story | — |\n| AL-T4 | 2026-10-04 | feature | open | a task under T2 | — |\n" +
            "| AL-T5 | 2026-10-05 | feature | open | a task under T3 | — |\n");
        File.WriteAllText(Path.Combine(alpha, "docs", "SPEC.md"),
            "# Alpha\n\n## 5. Non-functional requirements\n- fast\n\n## 6. Interfaces and dependencies\n- Depends on MindAttic.Vault for credentials.\n\n## 7. Next\n- later\n");
        db = TicketsDb.Open(Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db"));
        db.Import([new Repo("Alpha", alpha)]);
        db.SetLevel("AL-T1", TicketsDb.LevelFeature);
        db.SetLevel("AL-T2", TicketsDb.LevelStory);
        db.SetLevel("AL-T3", TicketsDb.LevelStory);
        db.SetLevel("AL-T4", TicketsDb.LevelTask);
        db.SetLevel("AL-T5", TicketsDb.LevelTask);
        db.AddLink("AL-T2", "AL-T1", "part-of");
        db.AddLink("AL-T3", "AL-T1", "part-of");
        db.AddLink("AL-T4", "AL-T2", "part-of");
        db.AddLink("AL-T5", "AL-T3", "part-of");
        // A requires link buried at task depth: AL-T1's direct children (AL-T2, AL-T3) don't show this themselves.
        db.AddLink("AL-T5", "AL-T4", "requires");
    }

    [TearDown]
    public void TearDown()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    [Test]
    public void The_reason_prompt_carries_the_whole_subtree_requires_link_and_spec_section_6()
    {
        var ws = new Workspace(root);
        var context = PlanContext.ForTicket(db, ws, "AL-T1", 12000);
        var prompt = PlanPrompts.Reason(context).User;

        Assert.That(prompt, Does.Contain("## Existing dependencies"));
        Assert.That(prompt, Does.Contain("AL-T5 requires AL-T4"));
        Assert.That(prompt, Does.Contain("## Interfaces and dependencies (docs/SPEC.md §6)"));
        Assert.That(prompt, Does.Contain("Depends on MindAttic.Vault for credentials."));
        Assert.That(prompt, Does.Not.Contain("later"), "section 7 shouldn't bleed into the §6 excerpt");
    }
}
