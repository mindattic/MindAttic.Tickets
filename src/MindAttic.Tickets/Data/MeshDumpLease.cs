using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace MindAttic.Tickets.Data;

/// <summary>
/// The mesh's <c>dump_commit</c> lease on the ticket database (M.ORCH-T2587, MindAttic.Orchestrator docs/MESH_ARCHITECTURE.md f):
/// before <c>tickets db sync</c> stages data/Tickets.db and its views, it takes the <c>mesh_claims</c> row
/// <see cref="Key"/> exactly as the Orchestrator's MeshClaims.Claim does (MeshLeases.DumpCommitKey: holder this machine, no
/// CLI, session or login, the same lease, grace and generation rule), and releases it at that generation once the commit
/// landed or failed. Every machine regenerates the files from the same shared SQL, so only the holder's commit is needed and
/// peers never stage them: git never merges the binary.
/// <para>Unused by <c>tickets db sync</c> since M.TIX-T1044 (the database is no longer committed); its connect timeout
/// (<see cref="ConnectTimeoutSeconds"/>) is still the one every shared-server connect waits.</para>
/// </summary>
public sealed class MeshDumpLease(string connection, string machine, int leaseMinutes, int graceMinutes, int connectTimeoutSeconds)
{
    /// <summary>The ticket database's lease key: the Orchestrator's MeshLeases.DumpCommitKey("MindAttic.Tickets").</summary>
    public const string Key = "DUMP_COMMIT:MindAttic.Tickets";

    public string Machine => machine;

    /// <summary>The Orchestrator's own settings file, whose mesh lease numbers this lease uses.</summary>
    public static string OrchestratorSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Orchestrator", "settings.json");

    /// <summary>This machine's lease, or null when it isn't in a mesh. Lease, grace and connect timeout are the Orchestrator's
    /// <c>ClaimLeaseMinutes</c>, <c>ClaimOrphanGraceMinutes</c> and <c>MeshConnectTimeoutSeconds</c> (its defaults when unset).</summary>
    public static MeshDumpLease? For(MeshFence? fence, string? settingsPath = null)
    {
        if (fence?.ConnectionString() is not { } connection) return null;
        var lease = 10;
        var grace = 30;
        var timeout = 5;
        try
        {
            var file = settingsPath ?? OrchestratorSettingsPath;
            if (File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                lease = Number(doc.RootElement, "claimLeaseMinutes") ?? lease;
                grace = Number(doc.RootElement, "claimOrphanGraceMinutes") ?? grace;
                timeout = Number(doc.RootElement, "meshConnectTimeoutSeconds") ?? timeout;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new(connection, fence.Machine, lease, grace, timeout);
    }

    /// <summary>The Orchestrator's <c>meshConnectTimeoutSeconds</c>, 5 when unset: how long a connect to the shared server waits.</summary>
    public static int ConnectTimeoutSeconds(string? settingsPath = null)
    {
        try
        {
            var file = settingsPath ?? OrchestratorSettingsPath;
            if (File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (Number(doc.RootElement, "meshConnectTimeoutSeconds") is > 0 and var n) return n;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return 5;
    }

    private static int? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    /// <summary>Takes the lease: its generation when granted, else null with why (another machine holds it, or the mesh database
    /// is unreachable, when nothing may be committed).</summary>
    public long? Take(out string? refused)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                DECLARE @now DATETIME2 = SYSUTCDATETIME();
                DECLARE @recovered DATETIME2 = (SELECT value_utc FROM dbo.mesh_state WHERE name = N'recovered_at');
                IF NOT EXISTS (SELECT 1 FROM dbo.mesh_claims WHERE ticket = @t)
                BEGIN TRY
                    INSERT dbo.mesh_claims (ticket, generation) VALUES (@t, 0);
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
                END CATCH;
                UPDATE dbo.mesh_claims SET
                    generation = generation + 1, granted = @now,
                    holder = @m, cli = NULL, session = NULL, login = NULL, repo = NULL,
                    renewed = @now, expires = DATEADD(MINUTE, @lease, @now)
                OUTPUT inserted.generation
                WHERE ticket = @t AND (holder IS NULL OR holder = @m OR
                    DATEADD(MINUTE, @grace, CASE WHEN @recovered > expires THEN @recovered ELSE expires END) < @now);
                SELECT holder FROM dbo.mesh_claims WHERE ticket = @t;
                """;
            cmd.Parameters.AddWithValue("@t", Key.ToUpperInvariant());
            cmd.Parameters.AddWithValue("@m", machine);
            cmd.Parameters.AddWithValue("@lease", Math.Max(1, leaseMinutes));
            cmd.Parameters.AddWithValue("@grace", Math.Max(0, graceMinutes));
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                refused = null;
                return r.GetInt64(0);
            }
            r.NextResult();
            var holder = r.Read() && !r.IsDBNull(0) ? r.GetString(0) : null;
            refused = $"{Key} is held by {holder ?? "another machine"}";
            return null;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            refused = $"the shared mesh database is unreachable ({ex.Message.Split('\n')[0].Trim()}), so {Key} can't be taken";
            return null;
        }
    }

    /// <summary>Gives the lease back at <paramref name="generation"/>; an unreachable database lets it lapse.</summary>
    public void Release(long generation)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                UPDATE dbo.mesh_claims SET holder = NULL, cli = NULL, session = NULL, login = NULL, expires = NULL, renewed = SYSUTCDATETIME()
                WHERE ticket = @t AND holder = @m AND generation = @g;
                """;
            cmd.Parameters.AddWithValue("@t", Key.ToUpperInvariant());
            cmd.Parameters.AddWithValue("@m", machine);
            cmd.Parameters.AddWithValue("@g", generation);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException) { }
    }

    private SqlConnection Open()
    {
        var c = new SqlConnection(connectTimeoutSeconds > 0
            ? new SqlConnectionStringBuilder(connection) { ConnectTimeout = connectTimeoutSeconds }.ConnectionString
            : connection);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = Schema;
        cmd.ExecuteNonQuery();
        return c;
    }

    /// <summary>The Orchestrator's MeshClaims tables this lease touches, made when the mesh database has none yet.</summary>
    internal const string Schema = """
        IF OBJECT_ID(N'dbo.mesh_claims') IS NULL
            CREATE TABLE dbo.mesh_claims (
                ticket NVARCHAR(64) NOT NULL PRIMARY KEY,
                holder NVARCHAR(128) NULL,
                cli INT NULL,
                session NVARCHAR(128) NULL,
                login NVARCHAR(256) NULL,
                repo NVARCHAR(256) NULL,
                generation BIGINT NOT NULL DEFAULT 0,
                granted DATETIME2 NULL,
                renewed DATETIME2 NULL,
                expires DATETIME2 NULL);
        IF OBJECT_ID(N'dbo.mesh_state') IS NULL
            CREATE TABLE dbo.mesh_state (
                name NVARCHAR(64) NOT NULL PRIMARY KEY,
                value_utc DATETIME2 NULL);
        """;
}
