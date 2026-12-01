using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A ticket whose only part-of parent belongs to another repo reads seated (it has a level and a parent), but
/// the plan check must flag it as cross-repo-seated: it sits in that repo's tree, not its own (M.TIX-T673).</summary>
public sealed class PlanCheckCrossRepoSeatedTests
{
    private static PlanTicket T(string repo, string id, string? level, string? parent, string? parentRepo) =>
        new(repo, id, null, TicketRules.Open, id, "—", [], level, parent, parentRepo);

    [Test]
    public void A_parent_in_another_repo_is_cross_repo_seated_but_still_seated()
    {
        var t = T("Alpha", "AL-T1", TicketsDb.LevelStory, "Beta-T1", "Beta");

        Assert.That(t.Seated, Is.True);
        Assert.That(t.CrossRepoSeated, Is.True);
    }

    [Test]
    public void A_parent_in_its_own_repo_is_not_cross_repo_seated()
    {
        var t = T("Alpha", "AL-T1", TicketsDb.LevelStory, "AL-T0", "Alpha");

        Assert.That(t.CrossRepoSeated, Is.False);
    }

    [Test]
    public void No_parent_is_not_cross_repo_seated()
    {
        var t = T("Alpha", "AL-T1", TicketsDb.LevelEpic, null, null);

        Assert.That(t.CrossRepoSeated, Is.False);
    }

    [Test]
    public void Plan_check_reports_the_cross_repo_parent_distinctly_from_unseated()
    {
        var tickets = new[] { T("Alpha", "AL-T1", TicketsDb.LevelStory, "Beta-T1", "Beta") };

        var findings = PlanCheck.Run(tickets, _ => "## Acceptance\n\n- Something\n\n## Why\n\nBecause.", ledger: null);

        Assert.That(findings.Where(f => f.Kind == PlanCheck.CrossRepoSeated).Select(f => f.Id), Is.EqualTo(new[] { "AL-T1" }));
        Assert.That(findings.Single(f => f.Kind == PlanCheck.CrossRepoSeated).Detail, Does.Contain("Beta-T1").And.Contain("Beta"));
    }

    [Test]
    public void Plan_check_does_not_report_it_for_a_same_repo_parent()
    {
        var tickets = new[]
        {
            T("Alpha", "AL-T1", TicketsDb.LevelFeature, null, null),
            T("Alpha", "AL-T2", TicketsDb.LevelStory, "AL-T1", "Alpha"),
        };

        var findings = PlanCheck.Run(tickets, _ => "## Acceptance\n\n- Something\n\n## Why\n\nBecause.", ledger: null);

        Assert.That(findings.Where(f => f.Kind == PlanCheck.CrossRepoSeated), Is.Empty);
    }
}
