using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using MindAttic.Tickets.Repos;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>
/// M.ORCH-T2596: with the shared SQL Server unreachable (here a name that never resolves, with a short connect timeout), the
/// CLI's reads come from <c>data/Tickets.db</c> and every write is refused clearly; with the SQLite file alone nothing changes.
/// </summary>
[NonParallelizable]
public sealed class OfflineReadsTests
{
    private const string Bogus = "Server=tcp:mindattic-tickets-unreachable.invalid;Database=MindAttic.Tickets;Integrated Security=True;" +
                                 "TrustServerCertificate=True;Encrypt=False;Pooling=False";

    private string root = "";
    private string file = "";
    private bool readsFromCopy;

    [SetUp]
    public void SetUp()
    {
        readsFromCopy = TicketsDb.ReadsFromCopy;
        TicketsDb.SharedConnectTimeoutSeconds = 2;
        root = Path.Combine(Path.GetTempPath(), "tickets-offline-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        File.WriteAllText(Path.Combine(dir, "docs", "USER_STORIES.md"),
            "---\ncodex: 1\nproject: Alpha\ncode: AL\nlayer: stories\nstatus: living\nupdated: 2026-12-02\n---\n\n# Alpha — User Stories\n\n" +
            "## Tickets\n> legend\n\n| ID | Date | Type | Status | Summary | Ref |\n|---|---|---|---|---|---|\n" +
            "| AL-T1 | 2026-12-01 | fix | open | alpha one | — |\n");
        file = Path.Combine(root, "MindAttic.Tickets", "data", "Tickets.db");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var db = TicketsDb.OpenFile(file);
        db.Import([new Repo("Alpha", dir)]);
        db.AddNote("AL-T1", "someone", "written before the outage");
    }

    [TearDown]
    public void TearDown()
    {
        TicketsDb.ReadsFromCopy = readsFromCopy;
        TicketsDb.SharedConnectTimeoutSeconds = null;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Test]
    public void Reads_come_from_the_copy_flagged_on_stderr_and_writes_are_refused()
    {
        TicketsDb.ReadsFromCopy = true;
        var before = File.ReadAllBytes(file);
        var error = Console.Error;
        var said = new StringWriter();
        Console.SetError(said);
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var db = TicketsDb.OpenOn(file, new TicketsServer(Bogus), backup: false);
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "a down server costs seconds");
            Assert.That(db.OfflineCopyFrom, Is.Not.Null);
            Assert.That(db.OnServer, Is.False);
            Assert.That(db.Notes("AL-T1").Select(n => n.Markdown), Is.EqualTo(new[] { "written before the outage" }));

            var refused = Assert.Throws<InvalidOperationException>(() => db.AddNote("AL-T1", "someone", "during the outage"))!;
            Assert.That(refused.Message, Does.Contain("shared ticket database unreachable"));
            Assert.Throws<InvalidOperationException>(() => db.Close("AL-T1", TicketRules.Closed, "abc123"));
            Assert.Throws<InvalidOperationException>(() => db.Add("Alpha", "fix", TicketRules.Open, "filed during the outage", "—"));
        }
        finally
        {
            Console.SetError(error);
        }
        Assert.That(File.ReadAllBytes(file), Is.EqualTo(before), "the copy is never written while the server is down");
        Assert.That(said.ToString(), Does.Contain("shared ticket database unreachable - showing the local copy from"));
    }

    [Test]
    public void Without_reads_from_the_copy_an_unreachable_server_still_fails()
    {
        TicketsDb.ReadsFromCopy = false;
        Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => TicketsDb.OpenOn(file, new TicketsServer(Bogus + ";Connect Timeout=2"), backup: false).Dispose());
    }

    [Test]
    public void The_sqlite_file_alone_is_unchanged()
    {
        TicketsDb.ReadsFromCopy = true;
        using var db = TicketsDb.OpenFile(file);
        Assert.That(db.OfflineCopyFrom, Is.Null);
        db.AddNote("AL-T1", "someone", "written to the file");
        Assert.That(db.Notes("AL-T1"), Has.Count.EqualTo(2));
    }

    [Test]
    public void A_server_on_this_machine_is_never_read_from_the_copy()
    {
        Assert.That(new TicketsServer(TicketsServer.DefaultConnection("localhost")).IsLocal(), Is.True);
        Assert.That(new TicketsServer(TicketsServer.DefaultConnection(@".\SQLEXPRESS")).IsLocal(), Is.True);
        Assert.That(new TicketsServer(Bogus).IsLocal(), Is.False);
    }
}
