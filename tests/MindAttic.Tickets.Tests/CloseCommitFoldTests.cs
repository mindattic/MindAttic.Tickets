using System.Diagnostics;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A close can fold its repo's regenerated docs/USER_STORIES.md into its own commit instead of needing a
/// second, view-only one (M.TIX-T635, R21/R33): --ref staged just stages it; --ref HEAD amends it in, unless HEAD is
/// already on its remote tracking branch.</summary>
public sealed class CloseCommitFoldTests
{
    private string root = "";
    private string repoDir = "";

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "wf-closefold-" + Guid.NewGuid().ToString("N"));
        repoDir = Path.Combine(root, "A");
        Directory.CreateDirectory(Path.Combine(repoDir, "docs"));
        Git("init", "-q", "-b", "main");
        Git("-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "--allow-empty", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(repoDir, "docs", "USER_STORIES.md"),
            "---\ncode: A\n---\n\n# A\n\n## Tickets\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| A-T1 | 2026-10-01 | fix | open | one | — |\n");
        Git("add", "-A");
        Git("-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", "A-T1 initial");
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repoDir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.That(p.ExitCode, Is.Zero, p.StandardError.ReadToEnd());
    }

    private string GitOut(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repoDir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Trim();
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
        psi.Environment["MINDATTIC_TICKETS_LOG_DB"] = Path.Combine(root, "log", "MindAttic.Log.db");
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var outp = p.StandardOutput.ReadToEnd();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, outp + err);
    }

    [Test]
    public void Ref_staged_stages_the_regenerated_view_without_committing()
    {
        Assert.That(Run("db", "migrate").Code, Is.Zero);
        var before = GitOut("rev-parse", "HEAD");

        var close = Run("ticket", "close", "A-T1", "--ref", "staged");
        Assert.That(close.Code, Is.Zero, close.Out);

        Assert.That(GitOut("rev-parse", "HEAD"), Is.EqualTo(before), "staged mode never commits");
        Assert.That(GitOut("diff", "--cached", "--name-only"), Does.Contain("docs/USER_STORIES.md"));
        Assert.That(close.Out, Does.Contain("staged for your next commit"));

        var shown = Run("ticket", "show", "A-T1", "--json");
        Assert.That(shown.Out, Does.Contain("\"ref\": \"staged\""));
    }

    [Test]
    public void Ref_head_folds_the_regenerated_view_into_the_current_commit()
    {
        Assert.That(Run("db", "migrate").Code, Is.Zero);
        var before = GitOut("rev-parse", "HEAD");

        var close = Run("ticket", "close", "A-T1", "--ref", "HEAD");
        Assert.That(close.Code, Is.Zero, close.Out);

        var after = GitOut("rev-parse", "HEAD");
        Assert.That(after, Is.Not.EqualTo(before), "HEAD mode amends: a new commit hash");
        Assert.That(GitOut("status", "--porcelain"), Is.Empty, "the view is committed, not left pending");
        Assert.That(GitOut("show", "--stat", "HEAD"), Does.Contain("USER_STORIES.md"));
        Assert.That(close.Out, Does.Contain("folded into its commit"));

        var shown = Run("ticket", "show", "A-T1", "--json");
        Assert.That(shown.Out, Does.Contain($"\"ref\": \"{after}\""));
    }

    [Test]
    public void Ref_head_refuses_to_amend_a_commit_already_on_its_remote_tracking_branch()
    {
        // A bare "remote" the local repo tracks, already holding the current HEAD.
        var remoteDir = Path.Combine(root, "A.remote.git");
        Process.Start(new ProcessStartInfo("git", $"init -q --bare \"{remoteDir}\"") { UseShellExecute = false })!.WaitForExit();
        Git("remote", "add", "origin", remoteDir);
        Git("push", "-q", "-u", "origin", "main");

        Assert.That(Run("db", "migrate").Code, Is.Zero);
        var before = GitOut("rev-parse", "HEAD");

        var close = Run("ticket", "close", "A-T1", "--ref", "HEAD");
        Assert.That(close.Code, Is.Zero, close.Out);

        Assert.That(GitOut("rev-parse", "HEAD"), Is.EqualTo(before), "already-pushed HEAD is never amended");
        Assert.That(close.Out, Does.Contain("couldn't be folded"));
        Assert.That(GitOut("diff", "--cached", "--name-only"), Does.Contain("docs/USER_STORIES.md"), "left staged instead");
    }
}
