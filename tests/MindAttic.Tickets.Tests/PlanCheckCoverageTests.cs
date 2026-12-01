using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A container's acceptance clauses must each be addressed by a child's summary or description, or the plan
/// check reports it (M.TIX-T628).</summary>
public sealed class PlanCheckCoverageTests
{
    [Test]
    public void AcceptanceClauses_reads_bullets_under_the_acceptance_heading()
    {
        var clauses = PlanCheck.AcceptanceClauses("Some prose.\n\n## Acceptance\n\n- Widgets can be created\n- Widgets can be exported\n");
        Assert.That(clauses, Is.EqualTo(new[] { "Widgets can be created", "Widgets can be exported" }));
    }

    [Test]
    public void AcceptanceClauses_falls_back_to_a_labelled_line_then_to_given_when_then()
    {
        Assert.That(PlanCheck.AcceptanceClauses("Acceptance: widgets export to PDF; widgets import from CSV"),
            Is.EqualTo(new[] { "widgets export to PDF", "widgets import from CSV" }));
        Assert.That(PlanCheck.AcceptanceClauses("Given a widget, when it is exported, then a PDF is written.").Count, Is.EqualTo(1));
        Assert.That(PlanCheck.AcceptanceClauses("No acceptance here at all."), Is.Empty);
    }

    private static PlanTicket Feature(string id, string? parent = null) =>
        new("Alpha", id, null, TicketRules.Open, id, "—", [], TicketsDb.LevelFeature, parent);

    private static PlanTicket Story(string id, string parent, string summary) =>
        new("Alpha", id, null, TicketRules.Open, summary, "—", [], TicketsDb.LevelStory, parent);

    [Test]
    public void A_clause_no_childs_summary_addresses_is_reported()
    {
        var tickets = new[]
        {
            Feature("AL-T1"),
            Story("AL-T2", "AL-T1", "Create a widget"),
        };
        string? Description(string id) => id == "AL-T1" ? "## Acceptance\n\n- Widgets can be created\n- Exporting a report to PDF\n" : null;

        var findings = PlanCheck.Run(tickets, Description, ledger: null);

        Assert.That(findings.Where(f => f.Kind == PlanCheck.NoCoverage).Select(f => f.Id), Is.EqualTo(new[] { "AL-T1" }));
        Assert.That(findings.Single(f => f.Kind == PlanCheck.NoCoverage).Detail, Does.Contain("Exporting a report to PDF"));
    }

    [Test]
    public void Every_clause_a_childs_summary_addresses_is_not_reported()
    {
        var tickets = new[]
        {
            Feature("AL-T1"),
            Story("AL-T2", "AL-T1", "Create a widget"),
            Story("AL-T3", "AL-T1", "Export a widget report to PDF"),
        };
        string? Description(string id) => id == "AL-T1" ? "## Acceptance\n\n- Widgets can be created\n- Exporting a report to PDF\n" : null;

        var findings = PlanCheck.Run(tickets, Description, ledger: null);

        Assert.That(findings.Where(f => f.Kind == PlanCheck.NoCoverage), Is.Empty);
    }
}
