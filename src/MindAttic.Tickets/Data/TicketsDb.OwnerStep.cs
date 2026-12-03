using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace MindAttic.Tickets.Data;

/// <summary>
/// The owner step (M.TIX-T739): on the mesh's shared server a node's login holds data rights only (M.ORCH-T2604), so the schema
/// is made and upgraded by MindAttic.Orchestrator's setup-node.ps1, as the server's administrator, with the T-SQL
/// <see cref="SchemaScript"/> prints (<c>tickets db schema --print</c>), once <see cref="ReadSchemaState"/> (<c>--check</c>) says
/// it's due. Whatever here would change the schema refuses, without those rights, with <see cref="OwnerStepNeeded"/>'s message
/// instead of the server's permission error.
/// </summary>
public sealed partial class TicketsDb
{
    /// <summary>What a login found on the database: whether the schema is this build's, whether the login may change the
    /// schema, whether it's <c>db_owner</c>, and the <c>schema_version</c> recorded (0 when none).</summary>
    public sealed record SchemaState(bool Current, bool CanChange, bool DbOwner, int Version);

    private const string RightsQuery =
        "SELECT CASE WHEN IS_ROLEMEMBER(N'db_owner') = 1 OR IS_ROLEMEMBER(N'db_ddladmin') = 1 OR IS_SRVROLEMEMBER(N'sysadmin') = 1 " +
        "OR HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'ALTER') = 1 THEN 1 ELSE 0 END, CASE WHEN IS_ROLEMEMBER(N'db_owner') = 1 THEN 1 ELSE 0 END";

    /// <summary>Whether <paramref name="connection"/>'s login may change the schema (create, alter and drop tables and triggers).</summary>
    private static bool CanChangeSchema(DbConnection connection) =>
        Convert.ToInt32(ScalarOn(connection, null, RightsQuery), CultureInfo.InvariantCulture) == 1;

    /// <summary>The message a command gets when it needs schema rights its login doesn't hold.</summary>
    internal static string OwnerStepNeeded(string why) =>
        $"{why}, and this login can't change the schema: a mesh node's login holds data rights only. Schema changes are " +
        "setup-node.ps1's owner step (MindAttic.Orchestrator), which applies 'tickets db schema --print' on the shared server as its " +
        "administrator: run setup-node.ps1, or run this as a login that owns the database.";

    private bool? schemaRights;

    /// <summary>Refuses <paramref name="doing"/> on SQL Server when this login can't change the schema: it lifts guard triggers
    /// or foreign-key checks, which only the database's owner may.</summary>
    private void RequireSchemaRights(string doing)
    {
        if (server is null) return;
        schemaRights ??= CanChangeSchema(db);
        if (schemaRights == false) throw new InvalidOperationException(OwnerStepNeeded($"{doing} lifts the ticket guards on {server.Describe()}"));
    }

    /// <summary>The schema and rights <paramref name="server"/> shows its own login, asked within <paramref name="connectTimeoutSeconds"/>.</summary>
    public static SchemaState ReadSchemaState(TicketsServer server, int? connectTimeoutSeconds = null)
    {
        using var connection = server.Open(connectTimeoutSeconds);
        // 2: every object there and every table's changes tracked, which the script does as well.
        var current = Convert.ToInt32(ScalarOn(connection, null, SchemaIsCurrent), CultureInfo.InvariantCulture) == 2;
        var version = Convert.ToInt32(ScalarOn(connection, null,
            "SELECT CASE WHEN OBJECT_ID(N'meta', N'U') IS NULL THEN 0 ELSE ISNULL((SELECT TRY_CAST(value AS int) FROM meta WHERE [key] = 'schema_version'), 0) END"),
            CultureInfo.InvariantCulture);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = RightsQuery;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new SchemaState(current, r.GetInt32(0) == 1, r.GetInt32(1) == 1, version);
    }

    /// <summary>Why the owner step has to run for a login that found <paramref name="state"/>, or null when it needn't.</summary>
    public static string? OwnerStepDue(SchemaState state) =>
        state.Version < SchemaVersion ? $"The ticket database's schema is version {state.Version}, behind this build's {SchemaVersion}."
        : !state.Current ? "The ticket database lacks a table, column, trigger, versioned table or change tracking this build needs."
        : state.DbOwner ? "This machine's login is db_owner on the ticket database; node logins get data rights only."
        : null;

    /// <summary>
    /// The whole SQL Server schema as idempotent T-SQL for sqlcmd (batches split by <c>GO</c>), the same statements an open
    /// runs: tables, added columns and indexes, the versioned tables made SYSTEM_VERSIONED, the guard triggers, change tracking,
    /// then <c>schema_version</c>. Run in the ticket database by a login that may change it. A versioned table that holds rows
    /// but isn't versioned yet stops it: its first versions are worked back from the ticket events (<see cref="Versioning"/>),
    /// which an open of the tickets CLI by such a login does.
    /// </summary>
    public static string SchemaScript()
    {
        var sql = new StringBuilder();
        void Batch(string statement) => sql.Append(AsciiLiterals(statement.Replace("\r\n", "\n", StringComparison.Ordinal))).Append("\nGO\n");
        Batch("SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;");
        foreach (var statement in ServerTableStatements()) Batch(statement);
        foreach (var v in TicketsServer.Versioned)
        {
            var body = new StringBuilder();
            body.Append($"IF OBJECT_ID(N'{v.Table}', N'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = N'{v.Table}' AND temporal_type = 2)\nBEGIN\n");
            body.Append($"    IF EXISTS (SELECT 1 FROM {v.Table}) THROW 50000, N'{v.Table} holds rows but is not versioned yet: open the tickets CLI once with a login that owns the database, so its first versions are worked out from the ticket events.', 1;\n");
            // A system-versioned table takes no INSTEAD OF trigger: the guard comes back as an AFTER trigger below.
            if (v.Table == "tickets") body.Append("    EXEC (N'DROP TRIGGER IF EXISTS tickets_no_delete');\n");
            foreach (var statement in new[] { PeriodColumns(v), HistoryTable(v) }.Concat(VersioningOn(v)))
                body.Append("    ").Append(ExecSql(statement)).Append(";\n");
            body.Append("END");
            Batch(body.ToString());
        }
        foreach (var statement in ServerTriggerStatements()) Batch(statement);
        Batch($"IF NOT EXISTS (SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID()) {ExecSql(ChangeTrackingOn())}");
        foreach (var table in TableOrder)
            Batch($"IF NOT EXISTS (SELECT 1 FROM sys.change_tracking_tables WHERE object_id = OBJECT_ID(N'{table}')) {ExecSql(TrackTable(table))}");
        Batch(SchemaVersionStatement(SchemaVersion));
        return sql.ToString();
    }

    /// <summary>Each <c>N'...'</c> literal holding a character beyond ASCII (the <c>'—'</c> a ticket's ref defaults to) written as
    /// <c>NCHAR</c>s instead, so the script reaches sqlcmd the same through every console code page and shell on its way.</summary>
    private static string AsciiLiterals(string sql) =>
        Regex.Replace(sql, @"N'([^']*[^\x00-\x7F][^']*)'", m =>
            "(" + string.Join(" + ", m.Groups[1].Value.Select(ch => ch > 127 ? $"NCHAR({(int)ch})" : $"N'{ch}'")) + ")");
}
