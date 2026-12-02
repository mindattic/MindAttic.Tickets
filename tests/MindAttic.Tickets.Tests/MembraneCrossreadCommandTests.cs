using System.Diagnostics;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>`tickets membrane crossread &lt;ID&gt; &lt;page...&gt;` (M.TIX-T669, M.TIX-T687): runs the link/heading check
/// and the src-identifier check over a membrane's pages and records the combined report as a "Crossread:" note, as
/// the real `tickets` runs it.</summary>
public sealed class MembraneCrossreadCommandTests
{
    private string root = "";

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-crossread-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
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
    public void Crossread_reports_broken_links_and_unmatched_spans_and_records_a_note()
    {
        MakeRepo("A", "AA", "| AA-T1 | 2026-10-01 | feature | open | the membrane | — |\n");
        var dir = Path.Combine(root, "A");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "src", "Program.cs"), "class RealName { }\n");
        File.WriteAllText(Path.Combine(dir, "docs", "PAGE.md"),
            "## One\n\nSee [ok](#one) and [broken](#two).\n\nUse `RealName` and `MadeUpName`.\n");
        Process.Start(new ProcessStartInfo("git", "add -A") { WorkingDirectory = dir, UseShellExecute = false })!.WaitForExit();

        Assert.That(Run("db", "migrate").Code, Is.Zero);

        var result = Run("membrane", "crossread", "AA-T1", "docs/PAGE.md");
        Assert.That(result.Code, Is.Not.Zero, result.Out);
        Assert.That(result.Out, Does.Contain("#two"));
        Assert.That(result.Out, Does.Contain("MadeUpName"));
        Assert.That(result.Out, Does.Contain("AA-T1 note"));

        var show = Run("ticket", "show", "AA-T1");
        Assert.That(show.Out, Does.Contain("Crossread:"));
        Assert.That(show.Out, Does.Contain("RealName"));
        Assert.That(show.Out, Does.Contain("MadeUpName"));
    }

    [Test]
    public void Crossread_passes_clean_when_every_link_and_span_resolves()
    {
        MakeRepo("A", "AA", "| AA-T1 | 2026-10-01 | feature | open | the membrane | — |\n");
        var dir = Path.Combine(root, "A");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "src", "Program.cs"), "class RealName { }\n");
        File.WriteAllText(Path.Combine(dir, "docs", "PAGE.md"), "## One\n\nSee [ok](#one).\n\nUse `RealName`.\n");
        Process.Start(new ProcessStartInfo("git", "add -A") { WorkingDirectory = dir, UseShellExecute = false })!.WaitForExit();

        Assert.That(Run("db", "migrate").Code, Is.Zero);

        var result = Run("membrane", "crossread", "AA-T1", "docs/PAGE.md");
        Assert.That(result.Code, Is.Zero, result.Out);
    }
}
