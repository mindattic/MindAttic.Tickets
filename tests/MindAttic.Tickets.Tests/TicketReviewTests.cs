using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Cli.Reasoning;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>What the review calls clear, and what keeps it from doing so (M.TIX-T1057).</summary>
public sealed class TicketReviewTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private string root = "";
    private TicketsDb db = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-review-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(alpha, ".git"));
        Directory.CreateDirectory(Path.Combine(alpha, "docs"));
        File.WriteAllText(Path.Combine(alpha, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-10-12\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-10-01 | feature | open | the feature | — |\n| AL-T2 | 2026-10-02 | feature | open | draw the map | — |\n" +
            "| AL-T3 | 2026-10-03 | feature | open | sound when a door opens | — |\n");
        db = TicketsDb.Open(Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db"));
        db.Import([new Repo("Alpha", alpha)]);
        db.SetLevel("AL-T1", "feature");
        foreach (var task in new[] { "AL-T2", "AL-T3" })
        {
            db.SetLevel(task, "task");
            db.AddLink(task, "AL-T1", "part-of");
        }
    }

    [TearDown]
    public void TearDown()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    // The history these tests write is of now, so a commit is made "later than it" by looking from the future.
    private ReviewReport Review(params MainCommit[] commits) => TicketReview.Find(db, "Alpha", commits, new ReviewOptions(), Now.AddDays(3));

    private static MainCommit Commit(string subject, double days = 1) =>
        ReviewWork.Parse($"0123456789abcdef\x1f{Now.AddDays(days):O}\x1f{subject}\x1e").Single();

    private static ReviewFinding? Of(ReviewReport r, string id, params string[] kinds) => r.Findings.FirstOrDefault(f => f.TicketId == id && kinds.Contains(f.Kind));

    [Test]
    public void A_ticket_another_supersedes_is_clear()
    {
        db.AddLink("AL-T3", "AL-T2", "supersedes");
        var found = Of(Review(), "AL-T2", TicketReview.Superseded);
        Assert.That(found?.Grade, Is.EqualTo(ReviewGrade.Clear));
        Assert.That(found!.By, Is.EqualTo("AL-T3"));
    }

    [Test]
    public void One_superseded_by_a_wont_do_ticket_or_by_each_other_is_not()
    {
        db.AddLink("AL-T3", "AL-T2", "supersedes");
        db.AddLink("AL-T2", "AL-T3", "supersedes");
        Assert.That(Review().Findings.Where(f => f.Grade == ReviewGrade.Clear), Is.Empty);
        db.RemoveLink("AL-T2", "AL-T3", "supersedes");
        db.CloseTree("AL-T3", TicketRules.WontDo, "no");
        Assert.That(Of(Review(), "AL-T2", TicketReview.Superseded), Is.Null);
    }

    [Test]
    public void One_being_worked_is_left_out()
    {
        db.AddLink("AL-T3", "AL-T2", "supersedes");
        db.SetWorking("AL-T2", "a@example.com", null);
        var report = Review();
        Assert.That(report.Findings.Where(f => f.TicketId == "AL-T2"), Is.Empty);
        Assert.That(report.Worked.Keys, Does.Contain("AL-T2"));
    }

    [Test]
    public void Its_own_quiet_commit_makes_a_task_done() =>
        Assert.That(Of(Review(Commit("The map is drawn (AL-T2)")), "AL-T2", TicketReview.Done)?.Grade, Is.EqualTo(ReviewGrade.Clear));

    [TestCase("The map is drawn (AL-T2, AL-T3)")]
    [TestCase("First half of the map (AL-T2)")]
    [TestCase("AL-T2's map is used by the door (AL-T3)")]
    public void Any_other_commit_is_only_doubtful(string subject) =>
        Assert.That(Of(Review(Commit(subject)), "AL-T2", TicketReview.NamedByCommit)?.Grade, Is.EqualTo(ReviewGrade.Doubtful));

    [Test]
    public void A_commit_of_today_says_nothing_yet() =>
        Assert.That(Of(Review(Commit("The map is drawn (AL-T2)", days: 2.5)), "AL-T2", TicketReview.Done, TicketReview.NamedByCommit), Is.Null);

    [Test]
    public void A_note_or_an_owner_label_since_keeps_it_open()
    {
        db.AddLabels("AL-T3", ["waiting-on-owner"]);
        db.AddNote("AL-T2", "ryan", "still wrong on the left");
        var r = Review(Commit("The map is drawn (AL-T2)", days: -1), Commit("The door sounds (AL-T3)"));
        Assert.That(Of(r, "AL-T2", TicketReview.NamedByCommit)?.Grade, Is.EqualTo(ReviewGrade.Doubtful));
        Assert.That(Of(r, "AL-T3", TicketReview.NamedByCommit)?.Grade, Is.EqualTo(ReviewGrade.Doubtful));
    }

    [Test]
    public void One_left_open_on_purpose_after_its_commit_is_only_doubtful()
    {
        // M.ORCH-T5461: the fix landed, then a note said to watch it before closing.
        db.AddNote("AL-T2", "ryan", "Left open: watch the memory after a redeploy, then close.");
        db.CloseTree("AL-T3", TicketRules.Closed, "x");
        db.Reopen("AL-T3", "came back");
        var r = Review(Commit("The map is drawn (AL-T2)", days: -1), Commit("The door sounds (AL-T3)", days: -1));
        Assert.That(r.Findings.Where(f => f.Applies && f.Kind == TicketReview.Done), Is.Empty);
        Assert.That(Of(r, "AL-T2", TicketReview.NamedByCommit)!.Evidence, Does.Contain("noted since"));
    }

    [Test]
    public void Several_commits_or_a_question_are_only_doubtful()
    {
        Assert.That(Of(Review(Commit("The map is drawn (AL-T2)"), Commit("The map has rivers (AL-T2)", days: 1.1)), "AL-T2", TicketReview.Done), Is.Null);
        Assert.That(Of(Review(Commit("The map says why it failed in the next run (AL-T2)")), "AL-T2", TicketReview.Done), Is.Null);
    }

    [Test]
    public void Age_alone_is_only_doubtful() =>
        Assert.That(TicketReview.Find(db, "Alpha", [], new ReviewOptions(), Now.AddDays(400)).Findings.Where(f => f.Kind == TicketReview.Stale).Select(f => f.Grade),
            Is.Not.Empty.And.All.EqualTo(ReviewGrade.Doubtful));

    [Test]
    public void Only_a_priority_nobody_set_is_filled()
    {
        db.SetPriority("AL-T1", 300);
        db.SetPriority("AL-T3", 5);
        db.SetPriority("AL-T3", 0);
        var r = Review();
        Assert.That(Of(r, "AL-T2", TicketReview.NoPriority)?.Priority, Is.EqualTo(300));
        Assert.That(Of(r, "AL-T3", TicketReview.OwnPriority)?.Applies, Is.False);
    }

    [Test]
    public void Closing_a_clear_one_says_who_and_why_and_reopening_undoes_it_for_good()
    {
        db.AddLink("AL-T3", "AL-T2", "supersedes");
        var report = Review();
        var (closed, left) = db.ApplyReviewed(Of(report, "AL-T2", TicketReview.Superseded)!, report, fence: null);
        Assert.That(left, Is.Null);
        Assert.That(closed[0], Has.Property("Status").EqualTo(TicketRules.WontDo).And.Property("Ref").EqualTo("superseded by AL-T3"));
        Assert.That(db.Notes("AL-T2").Single().Markdown, Does.StartWith(TicketsDb.ReviewCloseNote).And.Contain("AL-T3"));
        Assert.That(db.History("AL-T2").Last(e => e.Field == TicketsDb.ClosedByEvent).New, Is.EqualTo(TicketsDb.ReviewAuthor));

        Assert.That(db.Reopen("AL-T2")[0].Ref, Is.EqualTo("—"));
        Assert.That(Review().Findings.Where(f => f.TicketId == "AL-T2" && f.Applies), Is.Empty);
    }

    [Test]
    public void One_claimed_noted_or_changed_since_the_look_is_left()
    {
        db.AddLink("AL-T3", "AL-T2", "supersedes");
        var report = Review();
        db.SetWorking("AL-T2", "a@example.com", null);
        Assert.That(db.ApplyReviewed(Of(report, "AL-T2", TicketReview.Superseded)!, report, null).Left, Does.Contain("worked"));
        db.ClearWorking("AL-T2");
        Assert.That(db.ApplyReviewed(Of(report, "AL-T2", TicketReview.Superseded)!, report, null).Left, Does.Contain("changed"));
        Assert.That(db.Ticket("AL-T2")!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open));
    }

    private ReviewQuestion Ask(ReviewReport report) => ReviewPrompts.Question(db.Graph(), db.AllLabels(), db.QueueStates(), report, 40);

    private ReviewReport Old() => TicketReview.Find(db, "Alpha", [], new ReviewOptions(), Now.AddDays(400));

    private static string? Record(TicketsDb db, ReviewQuestion q, string id, ReviewProposal? p)
    {
        var c = q.Candidates.Single(x => x.Id == id);
        return db.RecordJudgement(id, c.JudgedOn, p, c.Trail, null);
    }

    [Test]
    public void A_declined_proposal_is_not_asked_about_again_until_the_ticket_changes()
    {
        Assert.That(Record(db, Ask(Old()), "AL-T2", new("AL-T2", "AL-T3", null, "the door draws it")), Is.Null);
        Assert.That(db.Labels("AL-T2"), Does.Contain(TicketsDb.ProposedObsoleteLabel));
        Assert.That(db.Ticket("AL-T2")!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open));
        Assert.That(Of(Old(), "AL-T2", TicketReview.Proposal), Is.Not.Null);

        Assert.That(db.DeclineProposal("AL-T2"), Is.EqualTo(new ReviewProposal("AL-T2", "AL-T3", null, "the door draws it")));
        Assert.That(db.Labels("AL-T2"), Does.Not.Contain(TicketsDb.ProposedObsoleteLabel));
        Assert.That(Ask(Old()).Candidates.Select(c => c.Id), Does.Not.Contain("AL-T2"));
        Assert.That(() => db.AcceptProposal("AL-T2", "ryan", null), Throws.InvalidOperationException);
    }

    [Test]
    public void Accepting_closes_an_obsolete_one_with_the_reason_and_ranks_a_feature_with_its_tree()
    {
        Record(db, Ask(Old()), "AL-T2", new("AL-T2", "AL-T3", null, "the door draws it"));
        var closed = db.AcceptProposal("AL-T2", "ryan", null).Closed[0];
        Assert.That(closed, Has.Property("Status").EqualTo(TicketRules.WontDo).And.Property("Ref").EqualTo("superseded by AL-T3: the door draws it"));

        var trail = db.ReviewTrails("Alpha")["AL-T1"];
        Assert.That(db.RecordJudgement("AL-T1", TicketsDb.JudgedOn(trail, TicketsDb.RankQuestion), new("AL-T1", null, 70, "doors matter"), trail, null), Is.Null);
        Assert.That(db.QueueState("AL-T1").Priority, Is.Not.EqualTo(70));
        Assert.That(db.AcceptProposal("AL-T1", "ryan", null).Ranked, Is.EquivalentTo(new[] { "AL-T1", "AL-T3" }));
        Assert.That(db.QueueState("AL-T3").Priority, Is.EqualTo(70));
    }

    [Test]
    public void An_answer_that_names_a_ticket_it_was_not_shown_is_dropped()
    {
        var q = Ask(Old());
        var a = ReviewPrompts.Parse("""{"answers":[{"id":"AL-T2","answer":"obsolete","by":"AL-T99","reason":"x"},{"id":"AL-T3","answer":"rank","rank":70,"reason":"y"},{"id":"AL-T98","answer":"keep"}]}""", q);
        Assert.That(a.Obsolete, Is.Empty);
        Assert.That(a.Ranks.Single(), Is.EqualTo(new ReviewProposal("AL-T1", null, 70, "y")));
        Assert.That(a.Answered, Is.EquivalentTo(new[] { "AL-T2", "AL-T3" }));
        Assert.That(a.Dropped, Has.Count.EqualTo(2));
    }
}
