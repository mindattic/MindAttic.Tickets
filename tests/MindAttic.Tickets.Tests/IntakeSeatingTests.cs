using System.Diagnostics;
using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using MindAttic.Tickets.Repos;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>Every non-epic ticket names its parent when filed, or is seated under the repo's Intake feature and flagged
/// (M.TIX-T539): by hand (`tickets ticket new`) and by automation (GitHub intake).</summary>
public sealed class IntakeSeatingTests
{
    private string root = "";

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-intake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private (int Code, string Out) Run(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = root };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "tickets.dll"));
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--root");
        psi.ArgumentList.Add(root);
        psi.Environment.Remove("MINDATTIC_TICKETS_DB");
        psi.Environment["COLUMNS"] = "400";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment[GitHubRepoIndex.FileEnvVar] = Path.Combine(root, "github.json");
        psi.Environment["MINDATTIC_TICKETS_LOG_DB"] = Path.Combine(root, "log", "MindAttic.Log.db");
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var outp = p.StandardOutput.ReadToEnd();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, outp);
    }

    private void MakeRepo(string name, string code, string rows)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        Process.Start(new ProcessStartInfo("git", "init -q -b main") { WorkingDirectory = dir, UseShellExecute = false })!.WaitForExit();
        File.WriteAllText(Path.Combine(dir, "docs", "USER_STORIES.md"),
            $"---\ncode: {code}\n---\n\n# {name}\n\n## Tickets\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" + rows);
    }

    [Test]
    public void A_ticket_filed_with_no_parent_is_seated_under_intake_and_flagged()
    {
        MakeRepo("A", "AA", "");
        Assert.That(Run("db", "migrate").Code, Is.Zero);

        var filed = Run("ticket", "new", "--repo", "A", "--type", "chore", "--summary", "something unparented");
        Assert.That(filed.Code, Is.Zero);
        var id = filed.Out.Trim();

        var shown = Run("ticket", "show", id, "--json");
        Assert.That(shown.Out, Does.Contain(TicketsDb.NeedsParentLabel));
        Assert.That(shown.Out, Does.Contain("\"part-of\""));
        Assert.That(shown.Out, Does.Contain("Intake"));
    }

    [Test]
    public void Filing_with_a_parent_or_as_an_epic_needs_no_intake_seating()
    {
        MakeRepo("A", "AA", "| AA-T1 | 2026-10-01 | feature | open | the epic | — |\n");
        Assert.That(Run("db", "migrate").Code, Is.Zero);
        Assert.That(Run("ticket", "level", "AA-T1", "epic").Code, Is.Zero);

        var withParent = Run("ticket", "new", "--repo", "A", "--type", "chore", "--summary", "a child", "--parent", "AA-T1");
        Assert.That(withParent.Code, Is.Zero);
        Assert.That(Run("ticket", "show", withParent.Out.Trim(), "--json").Out, Does.Not.Contain(TicketsDb.NeedsParentLabel));

        var epic = Run("ticket", "new", "--repo", "A", "--type", "chore", "--summary", "a new epic", "--level", "epic");
        Assert.That(epic.Code, Is.Zero);
        Assert.That(Run("ticket", "show", epic.Out.Trim(), "--json").Out, Does.Not.Contain(TicketsDb.NeedsParentLabel));
    }
}
