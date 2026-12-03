using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace MindAttic.Tickets.Data;

/// <summary>
/// The ticket database on SQL Server (M.TIX-T131, see <see cref="TicketsServer"/>): the dialect the queries are rewritten into
/// there, the write lock writers queue on, and <c>data/Tickets.db</c> kept a complete copy, brought up to the server once a
/// write commits: by the rows that changed where the server tracks changes (M.TIX-T344, see TicketsDb.Changes.cs), else
/// each table the write touched rewritten whole (the hooks read the file through stdlib sqlite3, and git keeps it).
/// </summary>
public sealed partial class TicketsDb
{
    /// <summary>The write transaction open on the connection, which every command joins.</summary>
    private DbTransaction? ambient;

    /// <summary>The tables written since the last copy into the file.</summary>
    private readonly HashSet<string> touched = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A write transaction: on SQL Server it takes the database's one write lock first (as SQLite's BEGIN IMMEDIATE
    /// does), and its commit copies what it changed into the file.</summary>
    private sealed class Tx(TicketsDb owner, DbTransaction inner) : IDisposable
    {
        private bool done;

        private DbTransaction Inner => inner;

        public static implicit operator DbTransaction(Tx t) => t.Inner;

        public void Commit()
        {
            inner.Commit();
            done = true;
            owner.ambient = null;
            // The lock goes with the copy's first question to the server (M.TIX-T734), one round trip fewer.
            try { owner.Copy(); }
            finally { owner.ReleaseWriteLock(); }
        }

        public void Dispose()
        {
            if (!done)
            {
                try { inner.Rollback(); }
                catch (InvalidOperationException) { } // already rolled back (a THROW in a trigger)
                owner.touched.Clear();
            }
            inner.Dispose();
            if (ReferenceEquals(owner.ambient, inner)) owner.ambient = null;
            if (!done) owner.ReleaseWriteLock();
        }
    }

    private const string WriteLock = "MindAttic.Tickets.write";

    private bool holdsWriteLock;

    private Tx Begin()
    {
        RefuseWhileOffline();
        if (server is not null)
        {
            // The lock is the session's, taken before the transaction begins (M.TIX-T137): a system-versioned table stamps every
            // row a transaction writes with the time the transaction began, so one begun before the last writer committed would
            // close that writer's row before it opened, which SQL Server refuses.
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'{WriteLock}', @LockMode = N'Exclusive', " +
                              "@LockOwner = N'Session', @LockTimeout = 15000; SELECT @r;";
            if (Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) < 0)
                throw new IOException("The ticket database on SQL Server stayed busy past its timeout.");
            holdsWriteLock = true;
            try { return Started(db.BeginTransaction()); }
            catch
            {
                ReleaseWriteLock();
                throw;
            }
        }
        var tx = db.BeginTransaction();
        if (TicketsServer.For(Path) is not null)
        {
            // Opened on the file, then waited on its lock while `tickets db server migrate` moved the database: a write here
            // would land in what's only a copy now.
            tx.Dispose();
            throw new InvalidOperationException("The ticket database just moved to SQL Server; run the command again.");
        }
        return Started(tx);
    }

    private Tx Started(DbTransaction tx)
    {
        ambient = tx;
        return new Tx(this, tx);
    }

    /// <summary>The statement that lets the write lock go, to lead the next batch sent once the write has committed; empty
    /// when it isn't held. <see cref="ReleasedWith"/> marks it gone once that batch has run.</summary>
    private string ReleaseFirst() =>
        holdsWriteLock && ambient is null ? $"EXEC sp_releaseapplock @Resource = N'{WriteLock}', @LockOwner = N'Session';\n" : "";

    private void ReleasedWith(string release)
    {
        if (release.Length > 0) holdsWriteLock = false;
    }

    private void ReleaseWriteLock()
    {
        if (!holdsWriteLock) return;
        holdsWriteLock = false;
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"EXEC sp_releaseapplock @Resource = N'{WriteLock}', @LockOwner = N'Session';";
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException) { } // the connection went, and its lock with it
    }

    [GeneratedRegex(@"^\s*(?:BEGIN TRY\s+)?(?:INSERT(?: OR \w+)? INTO|UPDATE(?: OR \w+)?|DELETE FROM)\s+(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex WriteTarget();

    /// <summary>Notes the table <paramref name="sql"/> wrote; written outside a transaction, it's copied into the file at once.</summary>
    private void Wrote(string sql, DbTransaction? tx)
    {
        if (server is null || WriteTarget().Match(sql) is not { Success: true } m) return;
        var table = m.Groups[1].Value;
        touched.Add(table);
        copyFreshUntil = 0;
        // The history trigger writes ticket_events (and row_md) on a status or ref change.
        if (table.Equals("tickets", StringComparison.OrdinalIgnoreCase)) touched.Add("ticket_events");
        fileCurrent = false;
        if (tx is null) Copy();
    }

    /// <summary>Brings the file up to SQL Server after a write: by the rows changed since the file's mark (M.TIX-T344), or,
    /// where the server tracks no changes, by rewriting each table written since the last copy. A copy that can't be made now
    /// (the file held past its timeout) is made by the next write's (it starts from the same mark), or by <c>tickets db sync</c>,
    /// which copies every table.</summary>
    private void Copy()
    {
        if (server is null || touched.Count == 0) return;
        if (!tracked) ReleaseWriteLock();
        var tables = TableOrder.Where(touched.Contains).ToList();
        touched.Clear();
        try
        {
            TicketsTrace.Time("copy into the file", () => { if (!TryCopyChanges()) CopyTables(db, null, Path, tables); });
            LastCopyError = null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) { LastCopyError = ex.Message; }
    }

    /// <summary>Runs <paramref name="sql"/> against the store as written (rewritten for SQL Server): a test planting rows no
    /// method would write (a link to nothing, an ID with a stray CR), on whichever store it's running against.</summary>
    internal void Plant(string sql, params (string Name, object? Value)[] args) => Exec(sql, null, args);

    /// <summary>Why the last copy into the file couldn't be made (null when it was), for <c>tickets db server</c> to say.</summary>
    public string? LastCopyError { get; private set; }

    /// <summary>Every table, parents before children (the order rows go in and the order the dump lists them).</summary>
    internal static readonly string[] TableOrder =
        ["meta", "repos", "epics", "stories", "backlog_items", "backlog_refs", "tickets", "ticket_events", "ticket_queue", "ticket_work", "ticket_notes", "ticket_descriptions", "ticket_names", "ticket_labels", "repo_renames", "id_history", "links", "blocks", "saved_filters",
         "milestones", "milestone_repos", "milestone_checks", "milestone_events", "milestone_pending", "ticket_scope"];

    /// <summary>Copies <paramref name="tables"/> from <paramref name="source"/> into the SQLite file at <paramref name="file"/>,
    /// replacing them, in one transaction with its guard triggers lifted and put back before it commits. The file's mark
    /// goes (<see cref="CopyMark"/>): these rows were read before the file was locked, so they vouch for no version, and the
    /// next copy by changes reads every table once.</summary>
    internal static void CopyTables(DbConnection source, DbTransaction? sourceTx, string file, IReadOnlyList<string> tables)
    {
        var rows = tables.Select(t => (Table: t, Rows: ReadAll(source, sourceTx, t))).ToList();
        InFile(file, (target, tx, lift) =>
        {
            lift();
            Replace(target, tx, rows);
            return (true, (CopyMark?)default(CopyMark));
        });
    }

    private static readonly string[] TriggerNames =
        ["tickets_no_delete", "tickets_append_only", "tickets_history", "repo_renames_no_delete", "repo_renames_no_update", "id_history_no_delete", "id_history_no_update",
         "ticket_notes_no_delete", "ticket_notes_no_update"];

    private static List<(string Column, object? Value)[]> ReadAll(DbConnection connection, DbTransaction? tx, string table)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT * FROM {table}";
        using var r = cmd.ExecuteReader();
        var rows = new List<(string, object?)[]>();
        while (r.Read()) rows.Add([.. Enumerable.Range(0, r.FieldCount).Select(i => (r.GetName(i), r.IsDBNull(i) ? null : r.GetValue(i)))]);
        return rows;
    }

    private static void Insert(DbConnection connection, DbTransaction tx, string table, (string Column, object? Value)[] row, bool quote) =>
        Raw(connection, tx,
            $"INSERT INTO {table} ({string.Join(", ", row.Select(c => quote && c.Column == "key" ? "[key]" : c.Column))}) VALUES ({string.Join(", ", row.Select((_, i) => "@p" + i))})",
            [.. row.Select((c, i) => ("@p" + i, c.Value))]);

    // ── The T-SQL a query becomes on SQL Server ─────────────────────────────

    [GeneratedRegex(@"\$(\w+)")] private static partial Regex Parameter();
    [GeneratedRegex(@"(?<![\w\[""'.])key(?![\w\]""'])", RegexOptions.IgnoreCase)] private static partial Regex KeyColumn();
    [GeneratedRegex(@"\.key(?![\w\]])", RegexOptions.IgnoreCase)] private static partial Regex QualifiedKey();
    [GeneratedRegex(@"^(\s*INSERT INTO \w+ \([^)]*\))\s*(VALUES.*?)\s+RETURNING (\w+)\s*$", RegexOptions.Singleline)] private static partial Regex Returning();
    [GeneratedRegex(@"^(\s*SELECT)(.*?)\s+LIMIT 1\s*$", RegexOptions.Singleline)] private static partial Regex Limit1();
    [GeneratedRegex(@"^\s*INSERT OR IGNORE INTO", RegexOptions.IgnoreCase)] private static partial Regex InsertOrIgnore();

    /// <summary>
    /// <paramref name="sql"/> as SQL Server takes it: <c>@</c> parameters, <c>COLLATE NOCASE</c> as a case-insensitive
    /// collation, SQLite's clock as T-SQL's, <c>RETURNING</c> as <c>OUTPUT</c>, <c>LIMIT 1</c> as <c>TOP 1</c>, <c>INSERT OR
    /// IGNORE</c> as an insert whose duplicate-key error is passed over, COUNT as a <c>bigint</c>, and the reserved
    /// <c>key</c> column bracketed. What has no such rewrite is written for both dialects where it's used.
    /// </summary>
    internal static string ToTransactSql(string sql)
    {
        var t = Parameter().Replace(sql, "@$1")
            .Replace("COLLATE NOCASE", "COLLATE " + TicketsServer.NoCase, StringComparison.OrdinalIgnoreCase)
            .Replace("strftime('%Y-%m-%dT%H:%M:%SZ', 'now')", "FORMAT(SYSUTCDATETIME(), 'yyyy-MM-ddTHH:mm:ssZ')", StringComparison.Ordinal)
            .Replace("AS TEXT)", "AS nvarchar(450))", StringComparison.OrdinalIgnoreCase)
            .Replace("COUNT(*)", "COUNT_BIG(*)", StringComparison.OrdinalIgnoreCase);
        t = QualifiedKey().Replace(t, ".[key]");
        t = KeyColumn().Replace(t, "[key]");
        if (Returning().Match(t) is { Success: true } r) t = $"{r.Groups[1].Value} OUTPUT INSERTED.{r.Groups[3].Value} {r.Groups[2].Value}";
        if (Limit1().Match(t) is { Success: true } l) t = $"{l.Groups[1].Value} TOP 1{l.Groups[2].Value}";
        if (InsertOrIgnore().IsMatch(t))
            t = $"BEGIN TRY {InsertOrIgnore().Replace(t, "INSERT INTO").TrimEnd().TrimEnd(';')}; END TRY BEGIN CATCH IF ERROR_NUMBER() NOT IN (2601, 2627) THROW; END CATCH";
        return t;
    }

    // ── What each dialect writes its own way ────────────────────────────────

    /// <summary>Sets a <c>meta</c> row.</summary>
    private void SetMeta(string key, string value, DbTransaction? tx = null)
    {
        if (server is null) Exec("INSERT OR REPLACE INTO meta (key, value) VALUES ($k, $v)", tx, ("$k", key), ("$v", value));
        else Exec("UPDATE meta SET value = $v WHERE key = $k; IF @@ROWCOUNT = 0 INSERT INTO meta (key, value) VALUES ($k, $v)", tx, ("$k", key), ("$v", value));
    }

    /// <summary>Holds off the foreign-key checks for the rest of <paramref name="tx"/> (a repo rename, an ID reassignment), as
    /// SQLite's <c>defer_foreign_keys</c> does; <see cref="CheckForeignKeys"/> puts them back and checks every row before commit.</summary>
    private void DeferForeignKeys(DbTransaction tx)
    {
        if (server is null) Exec("PRAGMA defer_foreign_keys = ON", tx);
        else foreach (var t in TicketsServer.Referencing) Exec($"ALTER TABLE {t} NOCHECK CONSTRAINT ALL", tx);
    }

    private void CheckForeignKeys(DbTransaction tx)
    {
        if (server is null) return; // SQLite checks the deferred keys at commit
        foreach (var t in TicketsServer.Referencing) Exec($"ALTER TABLE {t} WITH CHECK CHECK CONSTRAINT ALL", tx);
    }

    /// <summary>Lifts the guard triggers named for the rest of <paramref name="tx"/>; <see cref="EnsureSchema"/> puts them back.</summary>
    private void LiftGuards(DbTransaction tx, params string[] names) =>
        Exec(string.Concat(names.Select(n => $"DROP TRIGGER IF EXISTS {n};")), tx);

    private void EnsureServerSchema(DbTransaction? tx)
    {
        tx ??= ambient;
        if (tx is null)
        {
            // At open: the whole schema, the versioning step (M.TIX-T137) included, which backs the database up first; not
            // asked again while a recent check on this machine found it current (M.TIX-T734).
            if (RememberedSchema() is { } remembered)
            {
                tracked = remembered;
                schemaRemembered = true;
                return;
            }
            tracked = ServerSchema((SqlConnection)db, server!.Describe(), backupBeforeVersioning);
            return;
        }
        // Inside a write that lifted guard triggers: put them back before it commits.
        ServerTables(db, tx);
        ServerTriggers(db, tx);
    }

    /// <summary>
    /// The SQL Server schema on <paramref name="connection"/>, step by step as its <c>schema_version</c> rises: the tables
    /// (versions 1 to 5), the tickets made system-versioned (version 6, <see cref="Versioning"/>), then the guard triggers,
    /// then change tracking (version 9, <see cref="ChangeTracking"/>). Returns whether changes are tracked on every table.
    /// </summary>
    internal static bool ServerSchema(SqlConnection connection, string describe, bool backup = true)
    {
        // Every open asks this, and nearly every open finds the schema whole: one question, not one per table and trigger
        // (36 round trips, each tens of milliseconds once the server is across the internet, M.TIX-T342).
        try
        {
            if (Convert.ToInt32(ScalarOn(connection, null, SchemaIsCurrent), System.Globalization.CultureInfo.InvariantCulture) is >= 1 and var current) return current == 2;
        }
        catch (SqlException) { } // the question itself refused: the steps below ask one at a time, as they always did
        // A node login on the shared server holds data rights only (M.ORCH-T2604): the schema is the owner step's to change.
        if (!CanChangeSchema(connection)) throw new InvalidOperationException(OwnerStepNeeded($"{describe}'s schema is behind this build (schema {SchemaVersion})"));
        ServerTables(connection, null);
        Versioning(connection, describe, backup);
        ServerTriggers(connection, null);
        // Tried once as the schema rises to 9; a server that refuses keeps the whole-table copy, and the version still rises.
        var tracking = ChangeTracking(connection);
        // Unversioned (only between a migration's copy and its versioning step), it's 5's tables plus the estimate.
        Raw(connection, null, SchemaVersionStatement(IsVersioned(connection, null) ? SchemaVersion : 5));
        return tracking;
    }

    private static string SchemaVersionStatement(int version) =>
        $"IF NOT EXISTS (SELECT 1 FROM meta WHERE [key] = 'schema_version') INSERT INTO meta ([key], value) VALUES ('schema_version', '{version}') " +
        $"ELSE UPDATE meta SET value = '{version}' WHERE [key] = 'schema_version' AND CAST(value AS int) < {version}";

    /// <summary>1 when there's nothing for <see cref="ServerSchema"/> to do: every table, the estimate column and every guard
    /// trigger is there (asked as <see cref="ServerTables"/> and <see cref="ServerTriggers"/> ask), the versioned tables are
    /// versioned (as <see cref="IsVersioned()"/> asks) and <c>schema_version</c> is this build's or later; 2 when changes are
    /// tracked on every table as well (M.TIX-T344: the same question says how the file is copied); else 0.</summary>
    private static readonly string SchemaIsCurrent =
        "IF OBJECT_ID(N'meta', N'U') IS NULL SELECT 0 ELSE SELECT CASE WHEN " +
        string.Concat(TicketsServer.Tables.Select(create => $"OBJECT_ID(N'{Regex.Match(create, @"CREATE TABLE (\w+)").Groups[1].Value}', N'U') IS NOT NULL AND ")) +
        "COL_LENGTH(N'ticket_queue', N'estimate') IS NOT NULL AND COL_LENGTH(N'milestones', N'design') IS NOT NULL AND " +
        "COL_LENGTH(N'ticket_work', N'role') IS NOT NULL AND " +
        string.Concat(TicketsServer.Triggers.Select(t => $"OBJECT_ID(N'{t.Name}', N'TR') IS NOT NULL AND ")) +
        "(SELECT COUNT_BIG(*) FROM sys.tables WHERE temporal_type = 2 AND name IN (" + string.Join(", ", TicketsServer.Versioned.Select(v => $"N'{v.Table}'")) + $")) = {TicketsServer.Versioned.Length} AND " +
        $"EXISTS (SELECT 1 FROM meta WHERE [key] = 'schema_version' AND TRY_CAST(value AS int) >= {SchemaVersion}) " +
        $"THEN 1 + CASE WHEN {TrackedCondition()} THEN 1 ELSE 0 END ELSE 0 END";

    private static void ServerTables(DbConnection connection, DbTransaction? tx)
    {
        foreach (var statement in ServerTableStatements()) Raw(connection, tx, statement);
    }

    private static IEnumerable<string> ServerTableStatements()
    {
        foreach (var create in TicketsServer.Tables)
        {
            var table = Regex.Match(create, @"CREATE TABLE (\w+)").Groups[1].Value;
            yield return $"IF OBJECT_ID(N'{table}', N'U') IS NULL BEGIN {create} END";
        }
        // Schema 7 (M.TIX-T75): the effort estimate, added to a table made before it. Nullable, so a system-versioned table takes
        // it as it is (SQL Server adds it to the history table too).
        yield return "IF COL_LENGTH(N'ticket_queue', N'estimate') IS NULL ALTER TABLE ticket_queue ADD estimate bigint NULL";
        // Schema 13 (M.TIX-T610): a milestone's design, added to a table made before it.
        yield return "IF COL_LENGTH(N'milestones', N'design') IS NULL ALTER TABLE milestones ADD design nvarchar(max) NULL";
        // Schema 14 (M.TIX-T537): a claim's fuller agent identity, added to a table made before it.
        foreach (var column in new[] { "role", "subagent", "model" })
            yield return $"IF COL_LENGTH(N'ticket_work', N'{column}') IS NULL ALTER TABLE ticket_work ADD {column} nvarchar(450) NULL";
        // Schema 11 (M.TIX-T412): the indexes a ticket's history, the activity feed, the status reads and the queue seek on.
        foreach (var (table, name, columns) in TicketsServer.Indexes)
            yield return $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{table}') AND name = N'{name}') CREATE INDEX {name} ON {table} {columns}";
    }

    private static void ServerTriggers(DbConnection connection, DbTransaction? tx)
    {
        foreach (var statement in ServerTriggerStatements()) Raw(connection, tx, statement);
    }

    private static IEnumerable<string> ServerTriggerStatements() =>
        TicketsServer.Triggers.Select(t => $"IF OBJECT_ID(N'{t.Name}', N'TR') IS NULL {ExecSql(t.Body)}");

    /// <summary><paramref name="sql"/> as a statement of its own inside another (<c>EXEC (N'...')</c>), compiled when it runs.</summary>
    private static string ExecSql(string sql) => $"EXEC (N'{sql.Replace("'", "''", StringComparison.Ordinal)}')";

    /// <summary>A copy of the whole database beside the file (<c>&lt;file&gt;.&lt;UTC stamp&gt;.bak</c>, a SQLite file either way)
    /// before a bulk rewrite; returns its path.</summary>
    private string Backup()
    {
        var backup = $"{Path}.{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}.bak";
        if (server is null)
        {
            using var dest = new SqliteConnection($"Data Source={backup};Pooling=False");
            dest.Open();
            ((SqliteConnection)db).BackupDatabase(dest); // SQLite's online backup API: safe to run against the live, open connection
        }
        else CopyTables(db, ambient, backup, TableOrder);
        return backup;
    }

    // ── Moving the data between the file and SQL Server ─────────────────────

    public sealed record Copied(string Table, long Rows);

    /// <summary>
    /// Copies every table of the SQLite file at <paramref name="file"/> into the SQL Server database <paramref name="connection"/>
    /// names (created when it isn't there), checks each table's row count, then uses it on this machine. A server already
    /// holding tickets is left alone unless <paramref name="replace"/>, so a second run can't copy an older file over it.
    /// </summary>
    public static IReadOnlyList<Copied> MigrateToServer(string file, string connection, bool replace = false, bool configure = true)
    {
        TicketsServer.CreateDatabase(connection);
        var server = new TicketsServer(connection);
        using (var schema = new TicketsDbOn(server, versioning: false)) { } // creates the tables and triggers; versioned once the rows are in
        // The file's write lock is held from the copy until SQL Server is switched on: a ticket added meanwhile waits for it, then
        // opens on SQL Server (the setting is read at every open), rather than landing in the file after its rows were read.
        using var source = new SqliteConnection($"Data Source={System.IO.Path.GetFullPath(file)};Pooling=False");
        source.Open();
        Raw(source, null, "PRAGMA busy_timeout = 15000;");
        using var held = source.BeginTransaction(deferred: false);
        using var target = server.Open();
        using var tx = target.BeginTransaction();
        Raw(target, tx, "DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'MindAttic.Tickets.write', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 15000;");
        var there0 = Convert.ToInt64(ScalarOn(target, tx, "SELECT COUNT_BIG(*) FROM tickets"), System.Globalization.CultureInfo.InvariantCulture);
        if (there0 > 0 && !replace)
            throw new InvalidOperationException($"{server.Describe()} already holds {there0} tickets; pass --replace to copy {file} over them.");
        foreach (var (name, _) in TicketsServer.Triggers) Raw(target, tx, $"DISABLE TRIGGER {name} ON {TriggerTable(name)}");
        foreach (var t in TicketsServer.Referencing) Raw(target, tx, $"ALTER TABLE {t} NOCHECK CONSTRAINT ALL");
        foreach (var table in TableOrder.Reverse()) Raw(target, tx, $"DELETE FROM {table}");
        var copied = new List<Copied>();
        foreach (var table in TableOrder)
        {
            var rows = ReadAll(source, held, table);
            if (TicketsServer.Identities.Contains(table)) Raw(target, tx, $"SET IDENTITY_INSERT {table} ON");
            foreach (var row in rows) Insert(target, tx, table, row, quote: true);
            if (TicketsServer.Identities.Contains(table)) Raw(target, tx, $"SET IDENTITY_INSERT {table} OFF");
            var there = Convert.ToInt64(ScalarOn(target, tx, $"SELECT COUNT_BIG(*) FROM {table}"), System.Globalization.CultureInfo.InvariantCulture);
            if (there != rows.Count)
                throw new InvalidOperationException($"{table}: {rows.Count} rows read from {file} but {there} written to {server.Describe()}; nothing was changed.");
            copied.Add(new Copied(table, rows.Count));
        }
        foreach (var t in TicketsServer.Referencing) Raw(target, tx, $"ALTER TABLE {t} WITH CHECK CHECK CONSTRAINT ALL");
        foreach (var (name, _) in TicketsServer.Triggers) Raw(target, tx, $"ENABLE TRIGGER {name} ON {TriggerTable(name)}");
        tx.Commit();
        // Versioned now the rows are there, so each ticket's first versions are worked back from its events (M.TIX-T137).
        ServerSchema(target, server.Describe(), backup: false);
        if (configure) TicketsServer.Configure(connection);
        held.Rollback(); // nothing was written to the file; its lock goes now
        return copied;
    }

    /// <summary>Copies the SQL Server database back into the file at <paramref name="file"/> (every table) and stops using
    /// SQL Server on this machine: the file is the store again.</summary>
    public static IReadOnlyList<Copied> MigrateToSqlite(string file, string connection, bool configure = true)
    {
        using var source = new TicketsServer(connection).Open();
        CopyTables(source, null, file, TableOrder);
        if (configure) TicketsServer.Configure(null);
        return [.. TableOrder.Select(t => new Copied(t, Convert.ToInt64(ScalarOn(source, null, $"SELECT COUNT_BIG(*) FROM {t}"), System.Globalization.CultureInfo.InvariantCulture)))];
    }

    /// <summary>Rewrites every table of the file from SQL Server (<c>tickets db sync</c>): a copy a write couldn't make then
    /// is made now, and a file that's drifted is put right. Where the server tracks changes the file is marked with the
    /// version it's complete up to; where it doesn't yet, turning tracking on is tried again first. Nothing while the file
    /// is the store.</summary>
    public void CopyAll()
    {
        if (server is null) return;
        touched.Clear();
        fileCurrent = false;
        if (!tracked && ambient is null) tracked = ChangeTracking((SqlConnection)db);
        if (tracked && CopyWhole()) return;
        CopyTables(db, null, Path, TableOrder);
    }

    /// <summary>Each table's rows in the store and in the file, for <c>tickets db server</c>.</summary>
    public IReadOnlyList<(string Table, long Store, long File)> Counts()
    {
        using var file = new SqliteConnection($"Data Source={Path};Pooling=False;Mode=ReadOnly");
        file.Open();
        // One row of every table's count, one round trip to the server rather than one a table (M.TIX-T734).
        var sql = "SELECT " + string.Join(", ", TableOrder.Select(t => $"(SELECT COUNT(*) FROM {t})"));
        var store = CountsRow(db, sql);
        var copied = CountsRow(file, sql);
        return [.. TableOrder.Select((t, i) => (t, store[i], copied[i]))];
    }

    private static long[] CountsRow(DbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        r.Read();
        return [.. Enumerable.Range(0, r.FieldCount).Select(i => Convert.ToInt64(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))];
    }

    private static string TriggerTable(string trigger) =>
        trigger.StartsWith("tickets_", StringComparison.Ordinal) ? "tickets" : trigger.StartsWith("repo_renames", StringComparison.Ordinal) ? "repo_renames"
            : trigger.StartsWith("ticket_notes", StringComparison.Ordinal) ? "ticket_notes" : "id_history";

    private static object? ScalarOn(DbConnection connection, DbTransaction? tx, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    /// <summary>A database opened straight on a server (for creating its schema), whatever this machine has configured.</summary>
    private sealed class TicketsDbOn : IDisposable
    {
        private readonly SqlConnection connection;

        public TicketsDbOn(TicketsServer server, bool versioning = true)
        {
            connection = server.Open();
            if (versioning) ServerSchema(connection, server.Describe());
            else
            {
                ServerTables(connection, null);
                ServerTriggers(connection, null);
            }
        }

        public void Dispose() => connection.Dispose();
    }
}
