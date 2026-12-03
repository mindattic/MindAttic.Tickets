using Microsoft.Data.SqlClient;
using MindAttic.Tickets.Data;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>
/// M.ORCH-T2587: in a mesh, `tickets db sync` commits the ticket database only while holding the dump_commit lease, a
/// mesh_claims row written as the Orchestrator's MeshClaims.Claim writes it. Runs against a scratch database on this machine's
/// SQL Server (never MindAttic.Mesh) and is skipped with none reachable.
/// </summary>
[NonParallelizable]
public sealed class MeshDumpLeaseTests
{
    private string? database;
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("tickets-dumplease-").FullName;

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        if (database is null) return;
        SqlConnection.ClearAllPools();
        using var master = new SqlConnection(TestConnections.Patient(TicketsServer.DefaultConnection(database: "master")));
        master.Open();
        using var cmd = master.CreateCommand();
        cmd.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
        cmd.ExecuteNonQuery();
        database = null;
    }

    [Test]
    public void No_mesh_config_means_no_lease() => Assert.That(MeshDumpLease.For(null), Is.Null);

    [Test]
    public void The_lease_connects_to_the_configured_mesh_database()
    {
        Assume.That(Environment.GetEnvironmentVariable(MeshFence.EnvVar), Is.Null.Or.Empty, "a mesh connection in the environment");
        var config = Path.Combine(root, "database.json");
        File.WriteAllText(config, """{"SqlServer": "Server=localhost;Database=MindAttic.Mesh.Test;Integrated Security=true", "Machine": "rig"}""");
        var fence = MeshFence.Load(config)!;
        Assert.That(new SqlConnectionStringBuilder(fence.ConnectionString(config)).InitialCatalog, Is.EqualTo("MindAttic.Mesh.Test"));
    }

    [Test]
    public void Only_one_machine_holds_the_lease_and_a_release_frees_it_at_a_new_generation()
    {
        Assume.That(Environment.GetEnvironmentVariable(TicketsServer.TestEnvVar), Is.Null.Or.Empty, "a scratch server of its own");
        database = "MindAttic.Mesh.Test-" + Guid.NewGuid().ToString("N")[..12];
        var connection = TestConnections.Patient(TicketsServer.DefaultConnection(database: database));
        try { TicketsServer.CreateDatabase(connection); }
        catch (SqlException ex) { database = null; Assert.Ignore($"No SQL Server reachable on localhost: {ex.Message}"); }

        var rig = new MeshDumpLease(connection, "rig", 10, 30, 5);
        var laptop = new MeshDumpLease(connection, "laptop", 10, 30, 5);

        var first = rig.Take(out var refused);
        Assert.That(first, Is.EqualTo(1L));
        Assert.That(refused, Is.Null);
        Assert.That(laptop.Take(out refused), Is.Null);
        Assert.That(refused, Does.Contain("held by rig"));

        rig.Release(first!.Value);
        Assert.That(laptop.Take(out _), Is.EqualTo(2L), "a grant to a new holder bumps the generation");

        rig.Release(first.Value);
        Assert.That(rig.Take(out refused), Is.Null, "a stale generation's release frees nothing");
        Assert.That(refused, Does.Contain("held by laptop"));

        using var c = new SqlConnection(connection);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ticket, cli, session, login FROM dbo.mesh_claims;";
        using var r = cmd.ExecuteReader();
        Assert.That(r.Read(), Is.True);
        Assert.That(r.GetString(0), Is.EqualTo(MeshDumpLease.Key.ToUpperInvariant()));
        Assert.That(r.IsDBNull(1) && r.IsDBNull(2) && r.IsDBNull(3), Is.True, "no CLI, session or login on a dump_commit lease");
    }

    [Test]
    public void An_unreachable_mesh_database_refuses_the_lease()
    {
        var lease = new MeshDumpLease("Server=tcp:127.0.0.1,1;Database=MindAttic.Mesh.Test;Integrated Security=true;TrustServerCertificate=true", "rig", 10, 30, 1);
        Assert.That(lease.Take(out var refused), Is.Null);
        Assert.That(refused, Does.Contain("unreachable"));
    }
}
