using Microsoft.Data.SqlClient;
using MindAttic.Tickets.Data;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>setup-node.ps1's owner step for the ticket database (M.TIX-T739): <c>tickets db schema --print</c> builds the whole
/// schema on an empty database and changes nothing run again, and a login with data rights only meets a schema behind the build
/// with a message naming setup-node.ps1, not the server's permission error. Runs against a scratch database on this machine's
/// SQL Server, dropped afterwards; skipped with none reachable.</summary>
[NonParallelizable]
public sealed class SchemaOwnerStepTests
{
    private string? database;
    private string connection = null!;

    [SetUp]
    public void SetUp()
    {
        database = "MindAttic.Tickets.Test-" + Guid.NewGuid().ToString("N")[..12];
        connection = TestConnections.Patient(TicketsServer.DefaultConnection(database: database));
        try { TicketsServer.CreateDatabase(connection); }
        catch (SqlException ex)
        {
            database = null;
            Assert.Ignore($"No SQL Server reachable on localhost: {ex.Message}");
        }
    }

    [TearDown]
    public void TearDown()
    {
        if (database is null) return;
        SqlConnection.ClearAllPools();
        using var master = new SqlConnection(TestConnections.Patient(TicketsServer.DefaultConnection(database: "master")));
        master.Open();
        using var cmd = master.CreateCommand();
        cmd.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Runs the script as sqlcmd would: each batch between <c>GO</c> lines on its own.</summary>
    private void RunScript(SqlConnection c)
    {
        foreach (var batch in TicketsDb.SchemaScript().Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = batch;
            cmd.ExecuteNonQuery();
        }
    }

    private static void Run(SqlConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Test]
    public void The_printed_schema_builds_a_current_database_and_runs_again_unchanged()
    {
        using (var c = new SqlConnection(connection))
        {
            c.Open();
            RunScript(c);
            RunScript(c);
        }
        var state = TicketsDb.ReadSchemaState(new TicketsServer(connection));
        Assert.That(state.Current, Is.True, "every table, trigger, versioned table and tracked table is there");
        Assert.That(state.Version, Is.EqualTo(TicketsDb.SchemaVersion));
        Assert.That(state.CanChange, Is.True);

        var copy = Path.Combine(Path.GetTempPath(), database + ".db");
        using (var db = TicketsDb.OpenOn(copy, new TicketsServer(connection), backup: false))
            Assert.That(db.IsVersioned(), Is.True);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(copy);
    }

    [Test]
    public void A_data_only_login_meets_a_schema_behind_the_build_with_the_owner_step()
    {
        using var c = new SqlConnection(connection);
        c.Open();
        RunScript(c);
        Run(c, $"UPDATE meta SET value = '{TicketsDb.SchemaVersion - 1}' WHERE [key] = 'schema_version'");
        Run(c, "CREATE USER node_t739 WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER node_t739; ALTER ROLE db_datawriter ADD MEMBER node_t739; " +
               "GRANT EXECUTE TO node_t739; GRANT VIEW DEFINITION TO node_t739; GRANT VIEW CHANGE TRACKING ON SCHEMA::dbo TO node_t739;");
        Run(c, "EXECUTE AS USER = N'node_t739';");
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => TicketsDb.ServerSchema(c, "scratch"));
            Assert.That(ex!.Message, Does.Contain("setup-node.ps1"));
        }
        finally { Run(c, "REVERT;"); }
    }
}
