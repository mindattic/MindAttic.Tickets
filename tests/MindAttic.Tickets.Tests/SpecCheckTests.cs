using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>The read-only SPEC §4 drift check (M.TIX-T535): dangling citations, tree members missing from the SPEC,
/// status disagreements, and wont-do tickets still listed.</summary>
public sealed class SpecCheckTests
{
    private const string Spec = """
        # A — Product specification

        ## 3. Users and roles
        - someone

        ## 4. Requirements
        Status is **built** or **MS-n**.

        ### E1. First epic — A-T1 — built
        #### F1.1 First feature — A-T2 — built
        - **S1.1.1 A story with same-line prose** — A-T3 — built. As a user, I want X, so that Y.
        - **S1.1.2 A story with next-line prose** — A-T4 — MS-7
          As a user, I want Z.
        - Task A-T5 — built.

        ### E2. Second epic — A-T6 — MS-7
        #### F2.1 Absorbed tasks — A-T7 — built (A-T20, A-T21)

        ## 5. Non-functional requirements
        - something else, not read
        """;

    private static PlanTicket T(string id, string summary, string status = "open", string? level = "story", string? parent = null) =>
        new("A", id, null, status, summary, "—", [], level, parent);

    [Test]
    public void Section4_runs_from_its_heading_to_the_next_h2()
    {
        var section = SpecCheck.Section4(Spec)!;
        Assert.That(section, Does.StartWith("## 4. Requirements"));
        Assert.That(section, Does.Not.Contain("Non-functional"));
        Assert.That(section, Does.Not.Contain("## 3."));
    }

    [Test]
    public void No_section_4_is_null()
    {
        Assert.That(SpecCheck.Section4("# A\n\n## 3. Users\n- x\n"), Is.Null);
    }

    [Test]
    public void Citations_reads_every_recognized_line_shape()
    {
        var citations = SpecCheck.Citations(SpecCheck.Section4(Spec)!);
        Assert.That(citations.Select(c => (c.Id, c.Status)), Is.EqualTo(new[]
        {
            ("A-T1", "built"), ("A-T2", "built"), ("A-T3", "built"), ("A-T4", "MS-7"), ("A-T5", "built"),
            ("A-T6", "MS-7"), ("A-T7", "built"),
        }));
    }

    private static IReadOnlyList<SpecDrift> Compare(IReadOnlyList<PlanTicket> tickets, Dictionary<string, string[]>? milestones = null) =>
        SpecCheck.Compare(SpecCheck.Citations(SpecCheck.Section4(Spec)!), tickets, id => id,
            id => milestones is not null && milestones.TryGetValue(id, out var m) ? m : []);

    [Test]
    public void A_fully_matching_tree_has_no_drift()
    {
        var tickets = new[]
        {
            T("A-T1", "First epic", "closed", "epic"),
            T("A-T2", "First feature", "closed", "feature", "A-T1"),
            T("A-T3", "A story with same-line prose", "closed", "story", "A-T2"),
            T("A-T4", "A story with next-line prose", "open", "story", "A-T2"),
            T("A-T5", "A bare task", "closed", "task", "A-T2"),
            T("A-T6", "Second epic", "open", "epic"),
            T("A-T7", "Absorbed tasks", "closed", "feature", "A-T6"),
        };
        var drift = Compare(tickets, new() { ["A-T4"] = ["MS-7"], ["A-T6"] = ["MS-7"] });
        Assert.That(drift, Is.Empty);
    }

    [Test]
    public void A_cited_id_that_isnt_a_ticket_is_dangling()
    {
        var drift = Compare([T("A-T1", "First epic", "closed", "epic")]);
        Assert.That(drift.Select(d => (d.Kind, d.Id)), Does.Contain((SpecCheck.DanglingId, "A-T2")));
    }

    [Test]
    public void A_tree_story_not_cited_anywhere_is_missing_from_spec()
    {
        var tickets = new[]
        {
            T("A-T1", "First epic", "closed", "epic"),
            T("A-T2", "First feature", "closed", "feature", "A-T1"),
            T("A-T9", "Never written up", "open", "story", "A-T2"),
        };
        var drift = Compare(tickets);
        Assert.That(drift.Select(d => (d.Kind, d.Id)), Does.Contain((SpecCheck.MissingFromSpec, "A-T9")));
    }

    [Test]
    public void A_wont_do_ticket_is_never_reported_missing_even_when_uncited()
    {
        var tickets = new[] { T("A-T9", "Dropped idea", "wont-do", "story") };
        var drift = Compare(tickets);
        Assert.That(drift.Select(d => d.Id), Does.Not.Contain("A-T9"));
    }

    [Test]
    public void A_wont_do_ticket_still_cited_is_flagged()
    {
        var drift = Compare([T("A-T1", "First epic", "wont-do", "epic")]);
        Assert.That(drift.Select(d => (d.Kind, d.Id)), Does.Contain((SpecCheck.WontDoListed, "A-T1")));
    }

    [Test]
    public void Built_in_the_spec_but_still_open_is_a_status_mismatch()
    {
        var drift = Compare([T("A-T1", "First epic", "open", "epic")]);
        Assert.That(drift.Select(d => (d.Kind, d.Id)), Does.Contain((SpecCheck.StatusMismatch, "A-T1")));
    }

    [Test]
    public void A_milestone_the_ticket_isnt_actually_on_is_a_status_mismatch()
    {
        var drift = Compare([T("A-T6", "Second epic", "open", "epic")]); // A-T6 is cited as MS-7, no milestone given here
        Assert.That(drift.Select(d => (d.Kind, d.Id)), Does.Contain((SpecCheck.StatusMismatch, "A-T6")));
    }

    [Test]
    public void Tasks_are_never_reported_missing_even_when_uncited()
    {
        var tickets = new[]
        {
            T("A-T1", "First epic", "closed", "epic"),
            T("A-T2", "First feature", "closed", "feature", "A-T1"),
            T("A-T30", "An internal task nobody wrote up", "closed", "task", "A-T2"),
        };
        var drift = Compare(tickets);
        Assert.That(drift.Select(d => d.Id), Does.Not.Contain("A-T30"));
    }
}
