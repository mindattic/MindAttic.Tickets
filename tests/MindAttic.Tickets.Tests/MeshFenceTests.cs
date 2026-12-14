using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>
/// M.ORCH-T2584: with a mesh config, `tickets ticket close` checks the ticket's mesh_claims row in its own write transaction and
/// refuses a close by anyone but the claim's holder. The last test runs against scratch databases on this machine's SQL Server
/// (never MindAttic.Mesh or MindAttic.Tickets) and is skipped with none reachable.
/// </summary>
[NonParallelizable]
public sealed class MeshFenceTests
{
    private string root = null!;
    private readonly List<string> databases = [];

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("tickets-mesh-").FullName;

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        if (databases.Count == 0) return;
        SqlConnection.ClearAllPools();
        using var master = new SqlConnection(TestConnections.Patient(TicketsServer.DefaultConnection(database: "master")));
        master.Open();
        foreach (var database in databases)
        {
            using var cmd = master.CreateCommand();
            cmd.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
            cmd.ExecuteNonQuery();
        }
        databases.Clear();
    }

    private static readonly MeshFence Here = new("localhost", "MindAttic.Mesh.Test", "rig");

    [Test]
    public void A_claim_held_elsewhere_or_by_another_CLI_refuses_the_close()
    {
        Assert.That(Here.Refusal("AL-T1", null, null, null, () => 7), Is.Null, "never claimed, or released");
        Assert.That(Here.Refusal("AL-T1", "laptop", 4, null, () => 7), Does.Contain("claimed on laptop"));
        Assert.That(Here.Refusal("AL-T1", "RIG", 7, null, () => 7), Is.Null, "the holder itself");
        Assert.That(Here.Refusal("AL-T1", "rig", 4, "s1", () => 7, _ => true), Does.Contain("another CLI on this machine"));
        Assert.That(Here.Refusal("AL-T1", "rig", 4, null, () => null), Is.Null, "the owner closing by hand on the holding machine");
    }

    [Test]
    public void A_claim_whose_CLI_is_gone_does_not_refuse_the_close()
    {
        // M.TIX-T812: after a crash, the tickets dead CLI 30868 claimed must stay closable from this machine; another machine's
        // claim still refuses, alive or not, since its CLI can't be seen from here.
        Func<int, bool> alive = pid => pid != 30868;
        Assert.That(Here.Refusal("AL-T1", "rig", 30868, "s-before-crash", () => 7, alive), Is.Null, "the claim's CLI is gone");
        Assert.That(Here.Refusal("AL-T1", "rig", 4, "s1", () => 7, alive), Does.Contain("another CLI on this machine"), "a live one still fences");
        Assert.That(Here.Refusal("AL-T1", "laptop", 30868, null, () => 7, alive), Does.Contain("claimed on laptop"));
        Assert.That(MeshFence.IsCliAlive(0), Is.False);
    }

    [Test]
    public void The_fence_applies_only_on_the_mesh_databases_instance()
    {
        Assert.That(Here.SameInstance("Server=.;Database=MindAttic.Tickets;Integrated Security=true"), Is.True);
        Assert.That(Here.SameInstance("Server=tcp:localhost,1433;Database=MindAttic.Tickets;Integrated Security=true"), Is.True);
        Assert.That(Here.SameInstance("Server=100.64.0.9;Database=MindAttic.Tickets;Integrated Security=true"), Is.False);
    }

    [TestCase(@".\SQLEXPRESS", @"localhost\sqlexpress")]
    [TestCase(".", "localhost")]
    [TestCase("tcp:.,1433", "localhost")]
    [TestCase("tcp:Node1.Example.TS.net.,1433", "node1.example.ts.net")]
    [TestCase("np:node1.example.ts.net", "node1.example.ts.net")]
    [TestCase("node1.example.ts.net:1433", "node1.example.ts.net")]
    [TestCase("100.64.0.9, 1433", "100.64.0.9")]
    [TestCase("100.64.0.9,1500", "100.64.0.9,1500")]
    [TestCase("node1\\SQLEXPRESS,1433", "node1\\sqlexpress")]
    [TestCase("(local)\\SQLEXPRESS", "localhost\\sqlexpress")]
    [TestCase("fd7a:115c:a1e0::9", "fd7a:115c:a1e0::9")]
    public void A_data_source_normalises_to_its_instance(string dataSource, string instance) =>
        Assert.That(MeshFence.Instance(dataSource), Is.EqualTo(instance));

    private static readonly Dictionary<string, IReadOnlyCollection<System.Net.IPAddress>> Dns = new()
    {
        ["node1.example.ts.net"] = [System.Net.IPAddress.Parse("100.64.0.9")],
        ["100.64.0.9"] = [System.Net.IPAddress.Parse("100.64.0.9")],
        ["node2.example.ts.net"] = [System.Net.IPAddress.Parse("100.64.0.10")],
        ["db.example.com"] = [System.Net.IPAddress.Parse("100.64.0.9")],
    };

    private static IReadOnlyCollection<System.Net.IPAddress>? Lookup(string host) => Dns.GetValueOrDefault(host);

    [TestCase("node1", "node1.example.ts.net", true, TestName = "Tailnet short name and FQDN")]
    [TestCase("NODE1.example.ts.net.", "tcp:node1.example.ts.net,1433", true, TestName = "Case, trailing dot, prefix and default port")]
    [TestCase("node1.example.ts.net", "100.64.0.9", true, TestName = "FQDN and its tailnet IP")]
    [TestCase("db.example.com", "node1.example.ts.net", true, TestName = "Two names sharing an address")]
    [TestCase("node1", "node1.example.com", false, TestName = "Short name and a non-tailnet FQDN")]
    [TestCase("node1", "node10.example.ts.net", false, TestName = "Short name that is only a prefix of the first label")]
    [TestCase("node1.example.ts.net", "node2.example.ts.net", false, TestName = "Two tailnet hosts")]
    [TestCase("node1.example.ts.net", "unknown.example.org", false, TestName = "Unresolvable host")]
    [TestCase("node1\\SQLEXPRESS", "node1.example.ts.net", false, TestName = "Instance name differs")]
    [TestCase("node1.example.ts.net,1500", "100.64.0.9", false, TestName = "Port differs")]
    public void Spellings_of_one_instance_match_and_other_instances_do_not(string mesh, string tickets, bool same)
    {
        Assert.That(MeshFence.SameInstance(mesh, tickets, Lookup), Is.EqualTo(same));
        Assert.That(MeshFence.SameInstance(tickets, mesh, Lookup), Is.EqualTo(same));
    }

    [Test]
    public void No_mesh_config_means_no_fence()
    {
        Assume.That(Environment.GetEnvironmentVariable(MeshFence.EnvVar), Is.Null.Or.Empty, "a mesh connection in the environment");
        Assert.That(MeshFence.Load(Path.Combine(root, "missing.json")), Is.Null);
        var file = Path.Combine(root, "database.json");
        File.WriteAllText(file, """{"SqlServer": "Server=localhost;Database=MindAttic.Mesh.Test;Integrated Security=true", "Machine": "rig"}""");
        Assert.That(MeshFence.Load(file), Is.EqualTo(new MeshFence("localhost", "MindAttic.Mesh.Test", "rig")));
    }

    [Test]
    public void On_SQL_Server_a_stale_holder_cannot_close_and_the_new_holder_can()
    {
        Assume.That(Environment.GetEnvironmentVariable(TicketsServer.TestEnvVar), Is.Null.Or.Empty, "a scratch server of its own");
        var repo = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, "docs", "USER_STORIES.md"), StoryFile.NewFileText("Alpha", "AL", "2026-12-02"));
        var tickets = Scratch("MindAttic.Tickets.Test-");
        var mesh = Scratch("MindAttic.Mesh.Test-");
        Run(TestConnections.Patient(TicketsServer.DefaultConnection(database: mesh)), """
            CREATE TABLE dbo.mesh_claims (ticket NVARCHAR(64) NOT NULL PRIMARY KEY, holder NVARCHAR(128) NULL, cli INT NULL,
                session NVARCHAR(128) NULL, generation BIGINT NOT NULL DEFAULT 0);
            """);
        var file = Path.Combine(root, "copy", "Tickets.db");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var laptop = new MeshFence("localhost", mesh, "laptop");
        var rig = new MeshFence("localhost", mesh, "rig");

        using var db = TicketsDb.OpenOn(file, new TicketsServer(TestConnections.Patient(TicketsServer.DefaultConnection(database: tickets))), backup: false);
        db.Import([new Repo("Alpha", repo)]);
        var t = db.Add("Alpha", "fix", "open", "claimed twice", "—");
        // The laptop held generation 1, slept past the grace, and the rig was granted generation 2.
        Run(TestConnections.Patient(TicketsServer.DefaultConnection(database: mesh)),
            $"INSERT dbo.mesh_claims (ticket, holder, cli, generation) VALUES (N'{t.Id.ToUpperInvariant()}', N'rig', NULL, 2);");

        Assert.That(() => db.CloseTree(t.Id, fence: laptop), Throws.InvalidOperationException.With.Message.Contains("claimed on rig"));
        Assert.That(db.Ticket(t.Id)!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open), "the refused close rolled back");

        Assert.That(db.CloseTree(t.Id, fence: rig).Closed.Select(c => c.Id), Does.Contain(t.Id));
    }

    [Test]
    public void On_SQL_Server_closing_a_parent_is_refused_when_a_child_or_rolled_up_parent_is_claimed_elsewhere()
    {
        Assume.That(Environment.GetEnvironmentVariable(TicketsServer.TestEnvVar), Is.Null.Or.Empty, "a scratch server of its own");
        var repo = Path.Combine(root, "Alpha");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, "docs", "USER_STORIES.md"), StoryFile.NewFileText("Alpha", "AL", "2026-12-02"));
        var tickets = Scratch("MindAttic.Tickets.Test-");
        var mesh = Scratch("MindAttic.Mesh.Test-");
        var meshConnection = TestConnections.Patient(TicketsServer.DefaultConnection(database: mesh));
        Run(meshConnection, """
            CREATE TABLE dbo.mesh_claims (ticket NVARCHAR(64) NOT NULL PRIMARY KEY, holder NVARCHAR(128) NULL, cli INT NULL,
                session NVARCHAR(128) NULL, generation BIGINT NOT NULL DEFAULT 0);
            """);
        var file = Path.Combine(root, "copy", "Tickets.db");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var laptop = new MeshFence("localhost", mesh, "laptop");

        using var db = TicketsDb.OpenOn(file, new TicketsServer(TestConnections.Patient(TicketsServer.DefaultConnection(database: tickets))), backup: false);
        db.Import([new Repo("Alpha", repo)]);
        var parent = db.Add("Alpha", "feature", "open", "parent", "—");
        var child = db.Add("Alpha", "fix", "open", "child", "—");
        db.AddLink(child.Id, parent.Id, "part-of");

        // The child is the rig's: closing the parent with its children from the laptop would close it too.
        Run(meshConnection, $"INSERT dbo.mesh_claims (ticket, holder, cli, generation) VALUES (N'{child.Id.ToUpperInvariant()}', N'rig', 3, 1);");
        Assert.That(() => db.CloseTree(parent.Id, withChildren: true, fence: laptop),
            Throws.InvalidOperationException.With.Message.Contains($"would also close {child.Id.ToUpperInvariant()}: {child.Id.ToUpperInvariant()} is claimed on rig (CLI 3)"));
        Assert.That(() => db.Close(parent.Id, fence: laptop), Throws.InvalidOperationException, "still has an open child");
        Assert.That(db.Ticket(child.Id)!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open), "the refused close rolled back");
        Assert.That(db.Ticket(parent.Id)!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open));

        // The parent is the rig's: the laptop closing (or rejecting) its last child would roll the parent up closed.
        Run(meshConnection, $"UPDATE dbo.mesh_claims SET ticket = N'{parent.Id.ToUpperInvariant()}';");
        Assert.That(() => db.Close(child.Id, fence: laptop), Throws.InvalidOperationException.With.Message.Contains($"would also close {parent.Id.ToUpperInvariant()}"));
        Assert.That(() => db.Reject(child.Id, "not needed", laptop), Throws.InvalidOperationException.With.Message.Contains(parent.Id.ToUpperInvariant()));
        Assert.That(db.Ticket(child.Id)!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open), "the refused close rolled back");
        Assert.That(db.Ticket(parent.Id)!.Value.Ticket.Status, Is.EqualTo(TicketRules.Open));
    }

    private string Scratch(string prefix)
    {
        var database = prefix + Guid.NewGuid().ToString("N")[..12];
        try { TicketsServer.CreateDatabase(TestConnections.Patient(TicketsServer.DefaultConnection(database: database))); }
        catch (SqlException ex) { Assert.Ignore($"No SQL Server reachable on localhost: {ex.Message}"); }
        databases.Add(database);
        return database;
    }

    private static void Run(string connection, string sql)
    {
        using var c = new SqlConnection(connection);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
