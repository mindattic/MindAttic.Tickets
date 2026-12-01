using System.Diagnostics;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A closed leaf's handoff (M.TIX-T626: `ticket close --handoff`) and `tickets assemble &lt;membrane&gt;`, which
/// gathers what a membrane's required siblings handed off, as the real `tickets` runs them.</summary>
public sealed class AssembleCommandTests
{
    private string root = "";

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-assemble-" + Guid.NewGuid().ToString("N"));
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
        psi.Environment[Tickets.Repos.GitHubRepoIndex.FileEnvVar] = Path.Combine(root, "github.json");
        psi.Environment["MINDATTIC_TICKETS_LOG_DB"] = Path.Combine(root, "log", "MindAttic.Log.db");
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output + err.Result);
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
    public void Assemble_gathers_what_the_membrane_requires_and_marks_an_open_or_handoffless_sibling()
    {
        MakeRepo("A", "AA",
            "| AA-T1 | 2026-10-01 | feature | open | first part | — |\n" +
            "| AA-T2 | 2026-10-02 | feature | open | second part | — |\n" +
            "| AA-T3 | 2026-10-03 | feature | open | the membrane | — |\n");
        Assert.That(Run("db", "migrate").Code, Is.Zero);
        Assert.That(Run("ticket", "label", "add", "AA-T3", "membrane").Code, Is.Zero);
        Assert.That(Run("ticket", "link", "AA-T3", "requires", "AA-T1").Code, Is.Zero);
        Assert.That(Run("ticket", "link", "AA-T3", "requires", "AA-T2").Code, Is.Zero);

        Assert.That(Run("ticket", "close", "AA-T1", "--handoff", "Built the widget store at src/Widgets; exposes Widgets.Get(id).").Code, Is.Zero);
        // AA-T2 stays open: assemble should still report it, just with nothing to hand off yet.

        var assembled = Run("assemble", "AA-T3");
        Assert.That(assembled.Code, Is.Zero, assembled.Out);
        Assert.That(assembled.Out, Does.Contain("AA-T1"));
        Assert.That(assembled.Out, Does.Contain("Built the widget store"));
        Assert.That(assembled.Out, Does.Contain("AA-T2"));
        Assert.That(assembled.Out, Does.Contain("still open"));
    }

    [Test]
    public void Assemble_refuses_a_ticket_not_labelled_membrane()
    {
        MakeRepo("A", "AA", "| AA-T1 | 2026-10-01 | feature | open | not a membrane | — |\n");
        Assert.That(Run("db", "migrate").Code, Is.Zero);
        Assert.That(Run("assemble", "AA-T1").Code, Is.Not.Zero);
    }
}
