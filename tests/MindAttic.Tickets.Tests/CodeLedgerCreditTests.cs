using System.Diagnostics;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>The ledger's credit order (M.TIX-T631): a closed container's "ref: built:" note, then a seated ticket whose
/// title names the file, then history - a dedicated story over a repo-wide sweep, and a former-prefix citation resolved
/// instead of counted unseated.</summary>
public sealed class CodeLedgerCreditTests
{
    private string repoDir = "";

    [SetUp]
    public void SetUp()
    {
        repoDir = Path.Combine(Path.GetTempPath(), "wf-ledgercredit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoDir);
        Git("init", "-q", "-b", "main");
        Git("-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "--allow-empty", "-q", "-m", "init");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var f in Directory.EnumerateFiles(repoDir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(repoDir, recursive: true);
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repoDir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.That(p.ExitCode, Is.Zero, p.StandardError.ReadToEnd());
    }

    private void Commit(string file, string content, string subject)
    {
        var full = Path.Combine(repoDir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git("add", file);
        Git("-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", subject);
    }

    // Seated under a parent (PlanTicket.Seated): name and history credit only go to a seated ticket.
    private static PlanTicket T(string id, string summary, string status = "open", string? name = null, string? level = "story", string? @ref = "—") =>
        new("Alpha", id, name, status, summary, @ref ?? "—", [], level, "AL-T100");

    [Test]
    public void A_closed_containers_built_ref_credits_its_files_directly()
    {
        Commit("src/Widgets.cs", "// widgets", "random fix");
        var tickets = new[] { T("AL-T1", "Widget store", status: TicketRules.Closed, @ref: "built: src/Widgets.cs") };

        var ledger = CodeLedger.Build("Alpha", repoDir, tickets);

        var row = ledger.Rows.Single(r => r.Path == "src/Widgets.cs");
        Assert.That((row.Status, row.Ticket, row.How), Is.EqualTo((CodeLedger.Accounted, "AL-T1", "ref")));
    }

    [Test]
    public void A_seated_ticket_naming_the_files_behaviour_beats_a_history_match()
    {
        Commit("src/DependencyGraph.cs", "// graph", "AL-T9 unrelated bughunt sweep");
        var tickets = new[]
        {
            T("AL-T1", "The dependency graph model", status: TicketRules.Closed),
            T("AL-T9", "Repo-wide bughunt sweep", status: TicketRules.Closed),
        };

        var ledger = CodeLedger.Build("Alpha", repoDir, tickets);

        var row = ledger.Rows.Single(r => r.Path == "src/DependencyGraph.cs");
        Assert.That((row.Ticket, row.How), Is.EqualTo(("AL-T1", "name")));
    }

    [Test]
    public void A_dedicated_story_beats_a_repo_wide_sweep_task_that_also_touched_the_file()
    {
        // Neither ticket's title names this file, so the name-match fix doesn't short-circuit the history tie-break
        // this test targets.
        Commit("src/Impl712.cs", "// v1", "AL-T2 build the module");
        // A sweep task (reformat) that happens to touch many files, this one included.
        for (var i = 0; i < 5; i++) Commit($"src/Sweep{i}.cs", "// x", "AL-T3 reformat pass");
        Commit("src/Impl712.cs", "// v2 reformatted", "AL-T3 reformat pass");

        var tickets = new[]
        {
            T("AL-T2", "Something dedicated", status: TicketRules.Closed, level: "task"),
            T("AL-T3", "Reformat pass", status: TicketRules.Closed, level: "task"),
        };

        var ledger = CodeLedger.Build("Alpha", repoDir, tickets);

        Assert.That(ledger.Rows.Single(r => r.Path == "src/Impl712.cs").Ticket, Is.EqualTo("AL-T2"),
            "AL-T3 touched 6 files (a sweep); AL-T2 touched 1 (dedicated) - AL-T2 should win despite both being tasks");
    }

    [Test]
    public void A_commit_citing_a_former_prefix_id_resolves_through_it_instead_of_counting_unseated()
    {
        // The title deliberately doesn't name the file, so the name-match fix doesn't short-circuit the former-id
        // resolution this test targets.
        Commit("src/Impl833.cs", "// v1", "OLD-T5 build the module");
        var tickets = new[] { T("NEW-T5", "Something else entirely", status: TicketRules.Closed, level: "task") };

        var ledger = CodeLedger.Build("Alpha", repoDir, tickets, resolveId: id => id == "OLD-T5" ? "NEW-T5" : id);

        var row = ledger.Rows.Single(r => r.Path == "src/Impl833.cs");
        Assert.That((row.Status, row.Ticket, row.How), Is.EqualTo((CodeLedger.Accounted, "NEW-T5", "history")));
    }

    [Test]
    public void A_subject_naming_more_than_one_ticket_id_gives_no_history_credit()
    {
        // The titles deliberately don't name the file, so the name-match fix doesn't short-circuit this test either.
        Commit("src/Shared712.cs", "// v1", "AL-T6 AL-T7 shared fix across two tickets");
        var tickets = new[]
        {
            T("AL-T6", "Something else", status: TicketRules.Closed, level: "task"),
            T("AL-T7", "Something else too", status: TicketRules.Closed, level: "task"),
        };

        var ledger = CodeLedger.Build("Alpha", repoDir, tickets);

        var row = ledger.Rows.Single(r => r.Path == "src/Shared712.cs");
        Assert.That((row.Status, row.Ticket), Is.EqualTo((CodeLedger.Unaccounted, "")),
            "a commit naming several ticket IDs is too ambiguous to credit by history to any one of them");
    }
}
