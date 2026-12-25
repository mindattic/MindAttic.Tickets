using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Stories;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Data;

/// <summary>A link between two items (tickets or stories, by ID).</summary>
public sealed record Link(string From, string To, string Kind, string? Note);

/// <summary>One change to a ticket: its creation, or a status or ref change.</summary>
public sealed record TicketEvent(string TicketId, string At, string Field, string? Old, string? New);

/// <summary>One repo rename, kept forever so a repo (and its tickets) can be traced back to its original name.</summary>
public sealed record RepoRename(string OldName, string NewName, string At, string Reason);

/// <summary>What <see cref="TicketsDb.RenameRepo"/> did.</summary>
public sealed record RenameResult(string NewName, int TicketsMoved, string BackupPath);

/// <summary>A story row as stored.</summary>
public sealed record StoredStory(long Uid, string Repo, string Id, string? Status, string? Glyph, string Suffix, string Text,
    string Source, long? ParentUid, string? Epic, string? Section, string? Evidence, string? Acceptance);

/// <summary>What <see cref="TicketsDb.Import"/> found in one repo.</summary>
public sealed record ImportReport(string Repo, string Code, int Epics, int Stories, int BacklogItems, int Tickets, int Links, bool RoundTrips);

/// <summary>
/// The one Ticket database: every repo's stories (front-matter, epics, stories, backlog) and tickets in a
/// structured schema, with links between any of them (prerequisites included) and a history of every ticket
/// change. Each repo's file is also kept as ordered blocks, so <see cref="Export"/> rebuilds its
/// USER_STORIES.md byte-for-byte. Tickets are append-only (enforced by triggers): only status and ref change, but for the
/// recorded corrections (<see cref="CorrectType"/>, <see cref="CorrectSummary"/>, ID and repo changes).
/// </summary>
public sealed partial class TicketsDb : IDisposable
{
    /// <summary>10 (M.TIX-T347): <c>milestone_pending</c>, the additions to an active milestone its owner hasn't approved yet.
    /// 9 (M.TIX-T344): on SQL Server, change tracking on every table, so the file is brought up to date by the rows
    /// that changed; the file's own schema is 8's. 8 (M.TIX-T335): milestones, their repos, acceptance checks and history. 7 (M.TIX-T75): <c>ticket_queue.estimate</c>,
    /// a ticket's effort estimate in tokens. 6 (M.TIX-T137): on SQL Server, tickets, their queue state, work and links are
    /// system-versioned; the file's schema is 5's plus the estimate and the milestones.</summary>
    public const int SchemaVersion = 14;
    /// <summary>The local SQLite file: the store before SQL Server, now a mirror of the SQL Server on mindattic-01 kept for the hooks
    /// and offline reads. Ignored by git, never committed (M.TIX-T1044); the server's backups are MindAttic.Scheduler's.</summary>
    public const string RelativePath = "data/Tickets.db";
    /// <summary>The single-file dump before M.TIX-T1041: retired (it outgrew GitHub's 100 MB file limit) and ignored, so a
    /// tool still writing it can't commit it. The split dump that followed (<see cref="DumpFolderRelativePath"/>) is retired
    /// and ignored too (M.TIX-T1044).</summary>
    public const string DumpRelativePath = "data/Tickets.sql";
    /// <summary>The readable dump's folder (M.TIX-T1041): <see cref="DumpParts"/>, one file each. Ignored by git and no longer
    /// written by <c>tickets db sync</c> (M.TIX-T1044).</summary>
    public const string DumpFolderRelativePath = "data/dump";
    /// <summary>The most bytes one dump file holds (M.TIX-T1041): well under GitHub's 100 MB hard limit and its 50 MB warning.</summary>
    public const long DumpPartMaxBytes = 40L * 1024 * 1024;
    public const string EnvVar = "MINDATTIC_TICKETS_DB";

    /// <summary>The variable's name before the rename to MindAttic.Tickets (M.TIX-T120); still honoured when the new one isn't set.</summary>
    public const string LegacyEnvVar = "MINDATTIC_WORKFLOW_DB";

    /// <summary>This repo's folder name under the workspace root.</summary>
    public const string RepoName = "MindAttic.Tickets";

    /// <summary>Its folder name before the rename (M.TIX-T120), used while that folder hasn't been renamed yet.</summary>
    public const string LegacyRepoName = "MindAttic.Workflow";

    /// <summary>Kinds a <see cref="Link"/> may have; <c>requires</c> is a prerequisite (From waits for To).</summary>
    public static readonly IReadOnlyList<string> LinkKinds = ["requires", "related", "follow-up-of", "supersedes", "duplicates", "implements", "part-of"];

    /// <summary>The store: this SQLite file, or the SQL Server database once one is configured (M.TIX-T131).</summary>
    private readonly DbConnection db;

    /// <summary>The SQL Server database the data is kept in, or null while this file is the store.</summary>
    private readonly TicketsServer? server;

    public string Path { get; }

    /// <summary>Where the data is kept: this file's path, or the SQL Server database's server/name.</summary>
    public string Store => server?.Describe() ?? Path;

    public bool OnServer => server is not null;

    private TicketsDb(string path) : this(path, TicketsServer.For(System.IO.Path.GetFullPath(path))) { }

    private TicketsDb(string path, TicketsServer? server, bool backup = true)
    {
        Path = System.IO.Path.GetFullPath(path);
        backupBeforeVersioning = backup;
        var onServer = server is null ? null : OpenServer(server);
        this.server = onServer is null ? null : server;
        if (server is not null && onServer is null) OfflineCopyFrom = File.GetLastWriteTime(Path);
        // Pooling off: a pooled connection keeps the file open after Dispose, and git (or a delete) on Windows needs it closed.
        db = onServer ?? new SqliteConnection($"Data Source={Path};Pooling=False;" + (OfflineCopyFrom is null ? "Foreign Keys=True" : "Mode=ReadOnly"));
        try
        {
            if (OfflineCopyFrom is not null)
            {
                db.Open();
                Exec("PRAGMA busy_timeout = 15000;");
                WarnOffline();
                return;
            }
            if (server is null)
            {
                db.Open();
                Exec("PRAGMA busy_timeout = 15000; PRAGMA journal_mode = DELETE;");
            }
            TicketsTrace.Time("schema check", () => EnsureSchema());
        }
        catch
        {
            // Schema setup (or even Open) can throw on a corrupt or locked file; with pooling off, an undisposed
            // connection holds the file handle until a finalizer eventually runs, so a caller that retries each
            // refresh leaks handles and git (or a restore) can't replace the file in the meantime.
            db.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Where the database lives: <c>$MINDATTIC_TICKETS_DB</c> (or the legacy <c>$MINDATTIC_WORKFLOW_DB</c>) if set, else
    /// <c>&lt;root&gt;\MindAttic.Tickets\data\Tickets.db</c> (see <see cref="HomeFolder"/>). It never depends on the current
    /// folder, so agents in worktrees outside the workspace reach the same database.
    /// </summary>
    public static string DefaultPath(string? workspaceRoot = null) =>
        Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 } env ? env
            : Environment.GetEnvironmentVariable(LegacyEnvVar) is { Length: > 0 } legacy ? legacy
            : System.IO.Path.Combine(workspaceRoot ?? Workspace.DefaultRoot, HomeFolder(workspaceRoot), RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// <summary>This repo's folder: <see cref="RepoName"/>, or <see cref="LegacyRepoName"/> while only that one exists.</summary>
    public static string HomeFolder(string? workspaceRoot = null)
    {
        var root = workspaceRoot ?? Workspace.DefaultRoot;
        return !Directory.Exists(System.IO.Path.Combine(root, RepoName)) && Directory.Exists(System.IO.Path.Combine(root, LegacyRepoName)) ? LegacyRepoName : RepoName;
    }

    /// <summary>Opens (creating the schema if needed) the database at <paramref name="path"/>.</summary>
    public static TicketsDb Open(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return new TicketsDb(path);
    }

    /// <summary>The database kept on <paramref name="server"/>, its copy at <paramref name="path"/>, whatever this machine has
    /// configured (a test's scratch database).</summary>
    internal static TicketsDb OpenOn(string path, TicketsServer server, bool backup = true) => new(path, server, backup);

    /// <summary>Whether the versioning step backs the server database up before it changes the schema (always, but for tests).</summary>
    private readonly bool backupBeforeVersioning;

    /// <summary>The workspace database if it has been migrated; null while tickets still live in the markdown.</summary>
    public static TicketsDb? OpenIfMigrated(string? workspaceRoot = null)
    {
        var path = DefaultPath(workspaceRoot);
        if (!File.Exists(path)) return null;
        var w = new TicketsDb(path);
        try
        {
            // Asked of the store itself, not the copy (M.TIX-T734): a recent schema check on this machine already found it migrated.
            if (w.schemaRemembered) return w;
            if (Convert.ToInt64(ScalarOn(w.db, null, "SELECT COUNT(*) FROM repos"), CultureInfo.InvariantCulture) > 0)
            {
                w.RememberSchema();
                return w;
            }
        }
        catch
        {
            w.Dispose();
            throw;
        }
        w.Dispose();
        return null;
    }

    public void Dispose()
    {
        copy?.Dispose();
        db.Dispose();
    }

    /// <summary>
    /// Creates the schema (tables, indexes, triggers) if missing. Pass the active transaction when called from inside
    /// one of the sanctioned-exception methods (<see cref="Import"/>, <see cref="CorrectType"/>, <see cref="CorrectSummary"/>, <see cref="RenameRepo"/>,
    /// <see cref="ReassignTicketId"/>, <see cref="RecodeRepo"/>)
    /// that drop the tickets guard triggers and must put them back before committing — recreating them only after the
    /// commit would leave a window where another connection sees no append-only/no-delete guard on the tickets table.
    /// </summary>
    private void EnsureSchema(DbTransaction? tx = null)
    {
        if (server is not null) EnsureServerSchema(tx);
        else SqliteSchema(db, tx ?? ambient);
    }

    /// <summary>The SQLite schema (tables, indexes, guard triggers) on <paramref name="connection"/>: this file's, or the copy
    /// a SQL Server store keeps in it and its backups.</summary>
    internal static void SqliteSchema(DbConnection connection, DbTransaction? tx)
    {
        Raw(connection, tx,
            """
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS repos (
                name TEXT PRIMARY KEY,
                code TEXT NOT NULL UNIQUE,
                project TEXT, title TEXT, updated TEXT,
                front_matter TEXT NOT NULL DEFAULT '',
                bom INTEGER NOT NULL DEFAULT 0, crlf INTEGER NOT NULL DEFAULT 0, trailing_newline INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS blocks (
                repo TEXT NOT NULL REFERENCES repos(name), ordinal INTEGER NOT NULL,
                kind TEXT NOT NULL CHECK (kind IN ('raw', 'epic', 'story', 'backlog', 'tickets')),
                ref TEXT, text TEXT NOT NULL,
                PRIMARY KEY (repo, ordinal));
            CREATE TABLE IF NOT EXISTS epics (
                repo TEXT NOT NULL REFERENCES repos(name), key TEXT NOT NULL, title TEXT NOT NULL, anchor TEXT, ordinal INTEGER NOT NULL,
                PRIMARY KEY (repo, key));
            CREATE TABLE IF NOT EXISTS stories (
                uid INTEGER PRIMARY KEY, repo TEXT NOT NULL REFERENCES repos(name), story_id TEXT NOT NULL,
                parent_uid INTEGER REFERENCES stories(uid), epic TEXT, section TEXT, section_ref TEXT,
                status TEXT CHECK (status IS NULL OR status IN ('done', 'partial', 'planned')), glyph TEXT, suffix TEXT NOT NULL DEFAULT '',
                text TEXT NOT NULL, evidence TEXT, acceptance TEXT,
                source TEXT NOT NULL CHECK (source IN ('bullet', 'sub-bullet', 'table', 'backlog')), ordinal INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS stories_by_id ON stories (story_id);
            CREATE TABLE IF NOT EXISTS backlog_items (
                uid INTEGER PRIMARY KEY, repo TEXT NOT NULL REFERENCES repos(name), ordinal INTEGER NOT NULL, text TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS backlog_refs (
                item_uid INTEGER NOT NULL REFERENCES backlog_items(uid), story_id TEXT NOT NULL, PRIMARY KEY (item_uid, story_id));
            CREATE TABLE IF NOT EXISTS tickets (
                id TEXT PRIMARY KEY, repo TEXT NOT NULL REFERENCES repos(name), number INTEGER,
                date TEXT NOT NULL, type TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('open', 'closed', 'wont-do')),
                summary TEXT NOT NULL, ref TEXT NOT NULL DEFAULT '—', ordinal INTEGER NOT NULL,
                row_md TEXT);
            CREATE INDEX IF NOT EXISTS tickets_by_repo ON tickets (repo, ordinal);
            CREATE TABLE IF NOT EXISTS ticket_events (
                seq INTEGER PRIMARY KEY, ticket_id TEXT NOT NULL REFERENCES tickets(id), at TEXT NOT NULL,
                field TEXT NOT NULL, old TEXT, new TEXT);
            -- Schema 11 (M.TIX-T412): a ticket's history, the activity feed's worker lookup and the status history read by index.
            CREATE INDEX IF NOT EXISTS ticket_events_by_ticket ON ticket_events (ticket_id, seq);
            CREATE INDEX IF NOT EXISTS ticket_events_by_field ON ticket_events (field, seq);
            CREATE INDEX IF NOT EXISTS tickets_by_status ON tickets (status, repo);
            CREATE TABLE IF NOT EXISTS links (
                from_id TEXT NOT NULL, to_id TEXT NOT NULL,
                kind TEXT NOT NULL CHECK (kind IN ('requires', 'related', 'follow-up-of', 'supersedes', 'duplicates', 'implements', 'part-of')),
                note TEXT, PRIMARY KEY (from_id, to_id, kind), CHECK (from_id <> to_id));
            CREATE INDEX IF NOT EXISTS links_to ON links (to_id);
            -- Schema 2: approval and queue priority. No row means proposed at priority 0. No foreign key, so Import's
            -- per-repo ticket rebuild keeps a repo's queue state.
            CREATE TABLE IF NOT EXISTS ticket_queue (
                ticket_id TEXT PRIMARY KEY COLLATE NOCASE,
                approval TEXT NOT NULL DEFAULT 'proposed' CHECK (approval IN ('proposed', 'approved', 'rejected')),
                priority INTEGER NOT NULL DEFAULT 0,
                updated TEXT NOT NULL,
                estimate INTEGER);
            CREATE INDEX IF NOT EXISTS ticket_queue_by_approval ON ticket_queue (approval, priority);
            -- Schema 3: a repo's folder-name key can be renamed (RenameRepo); every rename is kept forever here,
            -- so the repo (and each of its tickets, via a 'repo' ticket_events row) traces back to its original name.
            CREATE TABLE IF NOT EXISTS repo_renames (
                seq INTEGER PRIMARY KEY, old_name TEXT NOT NULL, new_name TEXT NOT NULL, at TEXT NOT NULL, reason TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS repo_renames_by_old ON repo_renames (old_name);
            CREATE INDEX IF NOT EXISTS repo_renames_by_new ON repo_renames (new_name);
            CREATE TRIGGER IF NOT EXISTS repo_renames_no_delete BEFORE DELETE ON repo_renames
            BEGIN SELECT RAISE(ABORT, 'repo renames are never deleted'); END;
            CREATE TRIGGER IF NOT EXISTS repo_renames_no_update BEFORE UPDATE ON repo_renames
            BEGIN SELECT RAISE(ABORT, 'repo renames are append-only'); END;
            -- Schema 4: a ticket, story or epic ID (or a repo's code) can be reassigned (ReassignTicketId, RecodeRepo); every
            -- old ID is kept forever here and still resolves to the current one, so nothing that cites it ever dangles.
            CREATE TABLE IF NOT EXISTS id_history (
                seq INTEGER PRIMARY KEY, kind TEXT NOT NULL CHECK (kind IN ('ticket', 'story', 'epic', 'code')),
                old_id TEXT NOT NULL, new_id TEXT NOT NULL, at TEXT NOT NULL, reason TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS id_history_by_old ON id_history (old_id COLLATE NOCASE);
            CREATE TRIGGER IF NOT EXISTS id_history_no_delete BEFORE DELETE ON id_history
            BEGIN SELECT RAISE(ABORT, 'ID history is never deleted'); END;
            CREATE TRIGGER IF NOT EXISTS id_history_no_update BEFORE UPDATE ON id_history
            BEGIN SELECT RAISE(ABORT, 'ID history is append-only'); END;
            -- Schema 5 (M.TIX-T134): who a ticket is assigned to, the tokens reserved for it, and the session working it now
            -- (written by the Orchestrator, which runs the work). No row means none of them. No foreign key, as ticket_queue.
            CREATE TABLE IF NOT EXISTS ticket_work (
                ticket_id TEXT PRIMARY KEY COLLATE NOCASE,
                assignee TEXT, reserved INTEGER NOT NULL DEFAULT 0,
                login TEXT, session TEXT, since TEXT,
                updated TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ticket_work_by_login ON ticket_work (login);
            CREATE INDEX IF NOT EXISTS ticket_work_by_assignee ON ticket_work (assignee);
            -- M.TIX-T72: comments on a ticket, append-only (never deleted; only ticket_id moves, when the ticket's ID is
            -- reassigned). No foreign key, as ticket_queue, so Import's per-repo ticket rebuild keeps them.
            CREATE TABLE IF NOT EXISTS ticket_notes (
                seq INTEGER PRIMARY KEY, ticket_id TEXT NOT NULL COLLATE NOCASE,
                author TEXT NOT NULL, at TEXT NOT NULL, markdown TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ticket_notes_by_ticket ON ticket_notes (ticket_id, seq);
            CREATE TRIGGER IF NOT EXISTS ticket_notes_no_delete BEFORE DELETE ON ticket_notes
            BEGIN SELECT RAISE(ABORT, 'ticket notes are never deleted'); END;
            CREATE TRIGGER IF NOT EXISTS ticket_notes_no_update BEFORE UPDATE OF seq, author, at, markdown ON ticket_notes
            WHEN NEW.seq IS NOT OLD.seq OR NEW.author IS NOT OLD.author OR NEW.at IS NOT OLD.at OR NEW.markdown IS NOT OLD.markdown
            BEGIN SELECT RAISE(ABORT, 'ticket notes are append-only'); END;
            -- M.TIX-T73: a ticket's markdown description, kept apart from its one-line summary. No row means none. No foreign
            -- key, as ticket_queue; every change is a 'description' row in ticket_events.
            CREATE TABLE IF NOT EXISTS ticket_descriptions (
                ticket_id TEXT PRIMARY KEY COLLATE NOCASE,
                body TEXT NOT NULL,
                updated TEXT NOT NULL);
            -- Named ticket queries (M.TIX-T78), shared by the CLI's 'ticket list --filter' and Tickets Desktop's filter bar.
            CREATE TABLE IF NOT EXISTS saved_filters (
                name TEXT PRIMARY KEY COLLATE NOCASE, query TEXT NOT NULL, updated TEXT NOT NULL);
            -- M.TIX-T74: a ticket's labels (a component is a 'component:' label), lower-case. No foreign key, as ticket_queue.
            CREATE TABLE IF NOT EXISTS ticket_labels (
                ticket_id TEXT NOT NULL COLLATE NOCASE, label TEXT NOT NULL, added TEXT NOT NULL,
                PRIMARY KEY (ticket_id, label));
            CREATE INDEX IF NOT EXISTS ticket_labels_by_label ON ticket_labels (label);
            -- M.TIX-T313: a ticket's short friendly name, beside its summary and description. No row means none. No foreign key,
            -- as ticket_queue; every change is a 'name' row in ticket_events.
            CREATE TABLE IF NOT EXISTS ticket_names (
                ticket_id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                updated TEXT NOT NULL);
            -- Schema 8 (M.TIX-T335): milestones, each a checkable point on the way to a goal across one or more repos. Tickets and
            -- epics join one with a part-of link to its MS-<n> id (in links); every change is a milestone_events row. No foreign
            -- keys, as ticket_queue.
            CREATE TABLE IF NOT EXISTS milestones (
                id TEXT PRIMARY KEY COLLATE NOCASE, number INTEGER NOT NULL UNIQUE,
                name TEXT NOT NULL, goal TEXT NOT NULL DEFAULT '', ordinal INTEGER NOT NULL DEFAULT 0,
                state TEXT NOT NULL DEFAULT 'planned' CHECK (state IN ('planned', 'active', 'accepting', 'reached', 'dropped')),
                created TEXT NOT NULL, updated TEXT NOT NULL, activated TEXT, reached TEXT, reached_by TEXT);
            CREATE TABLE IF NOT EXISTS milestone_repos (
                milestone_id TEXT NOT NULL COLLATE NOCASE, repo TEXT NOT NULL, PRIMARY KEY (milestone_id, repo));
            -- A milestone's acceptance checks: evidence, not ticket counts. Only stored here; the Orchestrator runs them.
            CREATE TABLE IF NOT EXISTS milestone_checks (
                milestone_id TEXT NOT NULL COLLATE NOCASE, number INTEGER NOT NULL,
                kind TEXT NOT NULL CHECK (kind IN ('build', 'exists', 'harness', 'signoff')),
                description TEXT NOT NULL, repos TEXT, target TEXT,
                result TEXT NOT NULL DEFAULT 'unknown' CHECK (result IN ('unknown', 'pass', 'fail')),
                checked TEXT, evidence TEXT, PRIMARY KEY (milestone_id, number));
            CREATE TABLE IF NOT EXISTS milestone_events (
                seq INTEGER PRIMARY KEY, milestone_id TEXT NOT NULL COLLATE NOCASE, at TEXT NOT NULL,
                field TEXT NOT NULL, old TEXT, new TEXT);
            CREATE INDEX IF NOT EXISTS milestone_events_by_milestone ON milestone_events (milestone_id, seq);
            -- Schema 10 (M.TIX-T347): the scope lock. A ticket or epic added to an active or accepting milestone waits here, not
            -- in links, until its owner approves or declines it.
            CREATE TABLE IF NOT EXISTS milestone_pending (
                milestone_id TEXT NOT NULL COLLATE NOCASE, item TEXT NOT NULL COLLATE NOCASE, at TEXT NOT NULL, proposed_by TEXT,
                PRIMARY KEY (milestone_id, item));
            -- Schema 12 (M.TIX-T625): a ticket bound to one CLI agent ('tickets scope <agent> <IDs...>'), so the queue
            -- and allocation never hand it to a different agent and no other CLI closes it. No foreign key, as ticket_queue.
            CREATE TABLE IF NOT EXISTS ticket_scope (
                ticket_id TEXT PRIMARY KEY COLLATE NOCASE, agent TEXT NOT NULL, since TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ticket_scope_by_agent ON ticket_scope (agent);

            -- Append-only: a ticket is never deleted, and only its status and ref ever change.
            CREATE TRIGGER IF NOT EXISTS tickets_no_delete BEFORE DELETE ON tickets
            BEGIN SELECT RAISE(ABORT, 'tickets are never deleted; close one as wont-do instead'); END;
            CREATE TRIGGER IF NOT EXISTS tickets_append_only BEFORE UPDATE OF id, repo, number, date, type, summary, ordinal ON tickets
            WHEN NEW.id IS NOT OLD.id OR NEW.repo IS NOT OLD.repo OR NEW.number IS NOT OLD.number OR NEW.date IS NOT OLD.date
              OR NEW.type IS NOT OLD.type OR NEW.summary IS NOT OLD.summary OR NEW.ordinal IS NOT OLD.ordinal
            BEGIN SELECT RAISE(ABORT, 'tickets are append-only: only status and ref may change'); END;
            -- Every status or ref change is history; the row's original markdown no longer describes it.
            CREATE TRIGGER IF NOT EXISTS tickets_history AFTER UPDATE OF status, ref ON tickets
            WHEN NEW.status IS NOT OLD.status OR NEW.ref IS NOT OLD.ref
            BEGIN
                INSERT INTO ticket_events (ticket_id, at, field, old, new)
                    SELECT NEW.id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'status', OLD.status, NEW.status WHERE NEW.status IS NOT OLD.status;
                INSERT INTO ticket_events (ticket_id, at, field, old, new)
                    SELECT NEW.id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'ref', OLD.ref, NEW.ref WHERE NEW.ref IS NOT OLD.ref;
                UPDATE tickets SET row_md = NULL WHERE id = NEW.id;
            END;
            """);
        // Schema 7 (M.TIX-T75): a ticket's effort estimate in tokens, null while it has none; a file made before it gains the column.
        if (Convert.ToInt64(ScalarOn(connection, tx, "SELECT COUNT(*) FROM pragma_table_info('ticket_queue') WHERE name = 'estimate'"), CultureInfo.InvariantCulture) == 0)
            Raw(connection, tx, "ALTER TABLE ticket_queue ADD COLUMN estimate INTEGER");
        // Schema 13 (M.TIX-T610): a milestone's design, its home for what 'tickets reason' writes (milestones carry only a
        // Goal, with no description of their own); null while it has none. A file made before it gains the column.
        if (Convert.ToInt64(ScalarOn(connection, tx, "SELECT COUNT(*) FROM pragma_table_info('milestones') WHERE name = 'design'"), CultureInfo.InvariantCulture) == 0)
            Raw(connection, tx, "ALTER TABLE milestones ADD COLUMN design TEXT");
        // Schema 14 (M.TIX-T537): a claim's fuller agent identity (role, subagent id, model), beside its login/session;
        // null while it isn't known. A file made before it gains the columns.
        foreach (var column in new[] { "role", "subagent", "model" })
            if (Convert.ToInt64(ScalarOn(connection, tx, $"SELECT COUNT(*) FROM pragma_table_info('ticket_work') WHERE name = '{column}'"), CultureInfo.InvariantCulture) == 0)
                Raw(connection, tx, $"ALTER TABLE ticket_work ADD COLUMN {column} TEXT");
        Raw(connection, tx, $"INSERT INTO meta (key, value) VALUES ('schema_version', '{SchemaVersion}') " +
             $"ON CONFLICT (key) DO UPDATE SET value = excluded.value WHERE CAST(value AS INTEGER) < {SchemaVersion}");
    }

    /// <summary>Runs <paramref name="sql"/> on <paramref name="connection"/> as written (no dialect rewrite, no mirror).</summary>
    internal static int Raw(DbConnection connection, DbTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = n;
            p.Value = v ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd.ExecuteNonQuery();
    }

    // ── Import ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Migrates every repo's <c>docs/USER_STORIES.md</c> into the database (replacing what's there for those repos),
    /// derives links (story to epic, "blocked by" phrases, ticket refs naming other tickets or stories, and
    /// <paramref name="extraRequires"/>), then checks each repo exports back to its file byte-for-byte.
    /// </summary>
    public IReadOnlyList<ImportReport> Import(IEnumerable<Repo> repos, IReadOnlyDictionary<string, IReadOnlyList<string>>? extraRequires = null)
    {
        var docs = repos.Where(r => File.Exists(r.StoriesPath))
            .Select(r => (Repo: r, Bytes: File.ReadAllBytes(r.StoriesPath)))
            .Where(x => !IsPointer(x.Bytes)) // already migrated: its content lives here, not in the file
            .Select(x => (x.Repo, x.Bytes, Doc: StoryDocument.FromBytes(x.Bytes)))
            .Where(x => x.Doc.Code is not null)
            .ToList();

        // A repo the database has never seen, with no tickets yet, replaces nothing: it needs no lifted guards, so a mesh
        // node's data-only login can add it (M.TIX-T991).
        var fresh = docs.All(d => d.Doc.Tickets.Count == 0
            && Scalar("SELECT 1 FROM repos WHERE name = $r", null, ("$r", d.Repo.Name)) is null);
        if (!fresh) RequireSchemaRights("An import");
        using (var tx = Begin())
        {
            if (!fresh)
            {
                Exec("DROP TRIGGER IF EXISTS tickets_no_delete; DROP TRIGGER IF EXISTS tickets_append_only; DROP TRIGGER IF EXISTS tickets_history;", tx);
                foreach (var (repo, _, _) in docs)
                    foreach (var sql in new[]
                    {
                        "DELETE FROM backlog_refs WHERE item_uid IN (SELECT uid FROM backlog_items WHERE repo = $r)",
                        "DELETE FROM backlog_items WHERE repo = $r", "DELETE FROM stories WHERE repo = $r", "DELETE FROM epics WHERE repo = $r",
                        "DELETE FROM blocks WHERE repo = $r",
                        "DELETE FROM ticket_events WHERE ticket_id IN (SELECT id FROM tickets WHERE repo = $r)",
                        "DELETE FROM tickets WHERE repo = $r", "DELETE FROM repos WHERE name = $r",
                    })
                        Exec(sql, tx, ("$r", repo.Name));
            }
            foreach (var (repo, _, doc) in docs) ImportOne(repo, doc, tx);
            if (!fresh) EnsureSchema(tx); // put the triggers back before commit, so no other connection ever sees them missing
            tx.Commit();
        }

        var linkCounts = ImportLinks(docs.Select(d => (d.Repo, d.Doc)).ToList(), extraRequires);
        if (!fresh) SetMeta("migrated_at", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        return [.. docs.Select(d => new ImportReport(d.Repo.Name, d.Doc.Code!,
            d.Doc.Blocks.Count(b => b.Kind == BlockKind.Epic), d.Doc.Stories.Count,
            d.Doc.Blocks.Count(b => b.Kind == BlockKind.BacklogItem), d.Doc.Tickets.Count, linkCounts.GetValueOrDefault(d.Repo.Name),
            Export(d.Repo.Name) is { } bytes && bytes.SequenceEqual(d.Bytes)))];
    }

    private void ImportOne(Repo repo, StoryDocument doc, DbTransaction tx)
    {
        var fm = string.Join("\n", doc.FrontMatter.Select(kv => $"{kv.Key}: {kv.Value}"));
        Exec("INSERT INTO repos (name, code, project, title, updated, front_matter, bom, crlf, trailing_newline) VALUES ($n, $c, $p, $t, $u, $fm, $b, $cr, $tn)", tx,
            ("$n", repo.Name), ("$c", doc.Code), ("$p", doc.FrontMatter.GetValueOrDefault("project")), ("$t", doc.Title),
            ("$u", doc.FrontMatter.GetValueOrDefault("updated")), ("$fm", fm), ("$b", doc.Bom ? 1 : 0), ("$cr", doc.Crlf ? 1 : 0), ("$tn", doc.TrailingNewline ? 1 : 0));

        var storyUids = new List<long>();
        var ordinal = 0;
        var epicOrdinal = 0;
        foreach (var b in doc.Blocks)
        {
            string? reference = null;
            switch (b.Kind)
            {
                case BlockKind.Epic:
                    Exec(server is null
                            ? "INSERT OR REPLACE INTO epics (repo, key, title, anchor, ordinal) VALUES ($r, $k, $t, $a, $o)"
                            : "UPDATE epics SET title = $t, anchor = $a, ordinal = $o WHERE repo = $r AND key = $k; " +
                              "IF @@ROWCOUNT = 0 INSERT INTO epics (repo, key, title, anchor, ordinal) VALUES ($r, $k, $t, $a, $o)", tx,
                        ("$r", repo.Name), ("$k", b.Epic!.Key), ("$t", b.Epic.Title), ("$a", b.Epic.Anchor), ("$o", epicOrdinal++));
                    reference = b.Epic.Key;
                    break;
                case BlockKind.Story:
                    var s = b.Story!;
                    var uid = (long)Scalar(
                        """
                        INSERT INTO stories (repo, story_id, parent_uid, epic, section, section_ref, status, glyph, suffix, text, evidence, acceptance, source, ordinal)
                        VALUES ($r, $id, $p, $e, $sec, $sr, $st, $g, $suf, $txt, $ev, $ac, $src, $o) RETURNING uid
                        """, tx,
                        ("$r", repo.Name), ("$id", s.Id), ("$p", s.Parent is { } pi ? storyUids[pi] : null), ("$e", s.Epic), ("$sec", s.Section),
                        ("$sr", s.SectionRef), ("$st", s.Status), ("$g", s.Glyph), ("$suf", s.Suffix), ("$txt", s.Text), ("$ev", s.Evidence),
                        ("$ac", s.Acceptance), ("$src", s.Source), ("$o", storyUids.Count))!;
                    storyUids.Add(uid);
                    reference = uid.ToString(CultureInfo.InvariantCulture);
                    break;
                case BlockKind.BacklogItem:
                    var item = (long)Scalar("INSERT INTO backlog_items (repo, ordinal, text) VALUES ($r, $o, $t) RETURNING uid", tx,
                        ("$r", repo.Name), ("$o", ordinal), ("$t", b.Backlog!.Text))!;
                    foreach (var id in b.Backlog.StoryIds)
                        Exec("INSERT OR IGNORE INTO backlog_refs (item_uid, story_id) VALUES ($i, $s)", tx, ("$i", item), ("$s", id));
                    reference = item.ToString(CultureInfo.InvariantCulture);
                    break;
            }
            Exec("INSERT INTO blocks (repo, ordinal, kind, ref, text) VALUES ($r, $o, $k, $ref, $t)", tx,
                ("$r", repo.Name), ("$o", ordinal++), ("$k", KindName(b.Kind)), ("$ref", reference), ("$t", b.Text));
        }

        var row = 0;
        foreach (var t in doc.Tickets)
            Exec("INSERT INTO tickets (id, repo, number, date, type, status, summary, ref, ordinal, row_md) VALUES ($id, $r, $n, $d, $ty, $st, $su, $ref, $o, $md)", tx,
                ("$id", t.Ticket.Id), ("$r", repo.Name), ("$n", t.Ticket.Number), ("$d", t.Ticket.Date), ("$ty", t.Ticket.Type),
                ("$st", t.Ticket.Status), ("$su", t.Ticket.Summary), ("$ref", t.Ticket.Ref), ("$o", row++), ("$md", t.Markdown));
    }

    private Dictionary<string, int> ImportLinks(List<(Repo Repo, StoryDocument Doc)> docs, IReadOnlyDictionary<string, IReadOnlyList<string>>? extraRequires)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var ticketRepo = Rows("SELECT id, repo FROM tickets", r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        var storyIds = Rows("SELECT DISTINCT story_id FROM stories", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
        var repos = docs.Select(d => d.Repo.Name).ToHashSet(StringComparer.Ordinal);

        using var tx = Begin();
        // Links from the migrated repos are derived again; links added by hand to other items are kept. 'supersedes' is
        // the one kind whose derived direction is flipped from the ticket whose Ref was actually parsed (from = the
        // superseding ticket, which can be in a different repo; to = the reimported ticket), so it also needs the to_id
        // side checked, or a stale 'supersedes' link survives a reimport of just the superseded ticket's repo.
        // The repos as one parameter each, which both dialects take (SQLite's json_each has no T-SQL twin with the same name).
        var names = repos.Select((r, i) => ("$r" + i, (object?)r)).ToArray();
        var inRepos = names.Length == 0 ? "(NULL)" : "(" + string.Join(", ", names.Select(n => n.Item1)) + ")";
        Exec($"DELETE FROM links WHERE note LIKE 'migrated:%' AND (from_id IN (SELECT id FROM tickets WHERE repo IN {inRepos}) " +
             $"OR from_id IN (SELECT story_id FROM stories WHERE repo IN {inRepos}) " +
             $"OR (kind = 'supersedes' AND to_id IN (SELECT id FROM tickets WHERE repo IN {inRepos})))", tx, names);
        void Link(string repo, string from, string to, string kind, string why)
        {
            if (from == to) return;
            if (Exec("INSERT OR IGNORE INTO links (from_id, to_id, kind, note) VALUES ($f, $t, $k, $n)", tx, ("$f", from), ("$t", to), ("$k", kind), ("$n", "migrated: " + why)) > 0)
                counts[repo] = counts.GetValueOrDefault(repo) + 1;
        }

        foreach (var (repo, doc) in docs)
        {
            foreach (var s in doc.Stories)
            {
                if (s.Epic is { } e) Link(repo.Name, s.Id, $"{doc.Code}-EPIC-{e}", "part-of", "story under its epic");
                if (s.Parent is { } p) Link(repo.Name, s.Id, doc.Stories[p].Id, "part-of", "sub-story");
            }
            foreach (var t in doc.Tickets.Select(x => x.Ticket))
            {
                foreach (Match m in BlockedBy().Matches(t.Summary))
                    if (ticketRepo.ContainsKey(m.Groups["id"].Value)) Link(repo.Name, t.Id, m.Groups["id"].Value, "requires", "blocked by in summary");
                var superseded = SupersededBy().Match(t.Ref);
                foreach (Match m in TicketId().Matches(t.Ref))
                {
                    var other = m.Value;
                    if (!ticketRepo.ContainsKey(other)) continue;
                    if (superseded.Success && superseded.Groups["id"].Value == other) Link(repo.Name, other, t.Id, "supersedes", "superseded by in ref");
                    else Link(repo.Name, t.Id, other, "related", "named in ref");
                }
                foreach (Match m in StoryDocument.StoryIdRef().Matches(t.Ref + " " + t.Summary))
                    if (storyIds.Contains(m.Value)) Link(repo.Name, t.Id, m.Value, "implements", "story named in ticket");
            }
        }
        if (extraRequires is not null)
            foreach (var (from, tos) in extraRequires)
                if (ticketRepo.TryGetValue(from, out var repo))
                    foreach (var to in tos.Where(ticketRepo.ContainsKey))
                        Link(repo, from, to, "requires", "orchestrator block setting");
        tx.Commit();
        return counts;
    }

    private static string KindName(BlockKind k) => k switch
    {
        BlockKind.Raw => "raw", BlockKind.Epic => "epic", BlockKind.Story => "story", BlockKind.BacklogItem => "backlog", _ => "tickets",
    };

    private static BlockKind KindOf(string k) => k switch
    {
        "raw" => BlockKind.Raw, "epic" => BlockKind.Epic, "story" => BlockKind.Story, "backlog" => BlockKind.BacklogItem, _ => BlockKind.Tickets,
    };

    /// <summary>The first line of the body of a migrated repo's USER_STORIES.md while it was only a pointer.</summary>
    public const string PointerMarker = "<!-- workflow-db: this repo's stories and tickets live in the MindAttic.Workflow database -->";

    /// <summary>The line after the front-matter of a repo's generated USER_STORIES.md view.</summary>
    public const string ViewMarker = "<!-- GENERATED from MindAttic.Tickets/data/Tickets.db by `tickets db render`. Do not edit: this file is rewritten from the database; change stories and tickets with the tickets CLI. -->";

    /// <summary>The marker views carried before the rename to MindAttic.Tickets (M.TIX-T120); a view that still has it is ours too.</summary>
    public const string LegacyViewMarker = "<!-- GENERATED from MindAttic.Workflow/data/workflow.db by `workflow db render`. Do not edit: this file is rewritten from the database; change stories and tickets with the workflow CLI. -->";

    /// <summary>A file the database wrote (a view, or an old pointer): never imported, since its content is already here.</summary>
    public static bool IsPointer(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes) is var s && (s.Contains(PointerMarker, StringComparison.Ordinal) || s.Contains(ViewMarker, StringComparison.Ordinal)
            || s.Contains(LegacyViewMarker, StringComparison.Ordinal));

    /// <summary>
    /// The repo's read-only USER_STORIES.md view: the file rebuilt from the database (<see cref="Export"/>) with
    /// <see cref="ViewMarker"/> after its front-matter, so links into it, the codex doctors and GitHub keep working.
    /// </summary>
    public byte[]? View(string repo) => AsView(Export(repo));

    private static byte[]? AsView(byte[]? bytes)
    {
        if (bytes is null) return null;
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var at = lines.Count > 0 && lines[0].Trim() == "---" ? lines.FindIndex(1, l => l.Trim() == "---") + 1 : 0;
        lines.Insert(Math.Max(at, 0), ViewMarker);
        return StoryDocument.Encode(string.Join("\n", lines), bom, crlf);
    }

    /// <summary>Writes the views that differ from what's on disk (all repos, or those named); returns the repos rewritten.</summary>
    public IReadOnlyList<string> Render(Workspace workspace, IEnumerable<string>? only = null)
    {
        var wanted = only?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        // Every repo's page at once when none is named (as each ticket command asks after its write): three queries, not three
        // a repo, which across the internet was hundreds of round trips (M.TIX-T342).
        var all = wanted is null ? ExportAll() : null;
        foreach (var (name, _) in Repos())
        {
            if (wanted is not null && !wanted.Contains(name)) continue;
            if (workspace.Find(name) is not { } repo || (all is null ? View(name) : AsView(all.GetValueOrDefault(name))) is not { } bytes) continue;
            if (File.Exists(repo.StoriesPath) && File.ReadAllBytes(repo.StoriesPath).SequenceEqual(bytes)) continue;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(repo.StoriesPath)!);
            File.WriteAllBytes(repo.StoriesPath, bytes);
            written.Add(name);
        }
        return written;
    }

    /// <summary>Repos whose USER_STORIES.md on disk isn't their current view: hand-edited, or not rendered since a change.</summary>
    public IReadOnlyList<string> StaleViews(Workspace workspace) =>
        [.. Repos().Select(r => r.Name).Where(n => workspace.Find(n) is { } repo &&
            !(File.Exists(repo.StoriesPath) && View(n) is { } v && File.ReadAllBytes(repo.StoriesPath).SequenceEqual(v)))];

    /// <summary>Adds a repo that has never had a USER_STORIES.md: front-matter, an empty backlog and an empty ticket log.</summary>
    public void AddRepo(Repo repo, string code, string? project = null)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wf-new-" + Guid.NewGuid().ToString("N"));
        var tmp = new Repo(repo.Name, dir);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(tmp.StoriesPath)!);
        try
        {
            File.WriteAllText(tmp.StoriesPath, StoryFile.NewFileText(project ?? repo.Name, code, TicketRules.Today()));
            Import([tmp]);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ── Export ──────────────────────────────────────────────────────────────

    /// <summary>The repo's USER_STORIES.md as bytes, rebuilt from the database (tickets as they are now); null for an unknown repo.</summary>
    public byte[]? Export(string repo)
    {
        var meta = Rows("SELECT bom, crlf, trailing_newline FROM repos WHERE name = $r", r => (r.GetInt64(0) == 1, r.GetInt64(1) == 1, r.GetInt64(2) == 1), ("$r", repo)).ToList();
        if (meta.Count == 0) return null;
        var (bom, crlf, trailing) = meta[0];
        var blocks = Rows("SELECT kind, text FROM blocks WHERE repo = $r ORDER BY ordinal", r => (KindOf(r.GetString(0)), r.GetString(1)), ("$r", repo)).ToList();
        var rows = Rows("SELECT id, date, type, status, summary, ref, row_md FROM tickets WHERE repo = $r ORDER BY ordinal",
            r => r.IsDBNull(6) ? StoryFile.FormatRow(new Ticket(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5))) : r.GetString(6),
            ("$r", repo)).ToList();
        var text = StoryDocument.Join(blocks.Select(b => b.Item2), rows, blocks.Select(b => b.Item1), trailing);
        return StoryDocument.Encode(text, bom, crlf);
    }

    /// <summary>Every repo's USER_STORIES.md as <see cref="Export"/> builds it, by repo name, read in three queries in all:
    /// from the file when it holds what the server does (M.TIX-T344, <see cref="FileIsCurrent"/>: the same rows with no
    /// download), else from the store.</summary>
    private Dictionary<string, byte[]> ExportAll()
    {
        if (FileIsCurrent())
        {
            try
            {
                using var file = new SqliteConnection($"Data Source={Path};Pooling=False;Mode=ReadOnly");
                file.Open();
                return ExportAll(file);
            }
            catch (SqliteException) { } // the file is held: the store answers, as it always did
        }
        return ExportAll(null);
    }

    private List<T> RowsFrom<T>(SqliteConnection? file, string sql, Func<DbDataReader, T> read) => file is null ? Rows(sql, read) : FileRows(file, sql, read);

    private Dictionary<string, byte[]> ExportAll(SqliteConnection? file)
    {
        var meta = RowsFrom(file, "SELECT name, bom, crlf, trailing_newline FROM repos", r => (Name: r.GetString(0), Bom: r.GetInt64(1) == 1, Crlf: r.GetInt64(2) == 1, Trailing: r.GetInt64(3) == 1));
        var blocks = RowsFrom(file, "SELECT repo, kind, text FROM blocks ORDER BY repo, ordinal", r => (Repo: r.GetString(0), Kind: KindOf(r.GetString(1)), Text: r.GetString(2)))
            .ToLookup(b => b.Repo, StringComparer.Ordinal);
        var rows = RowsFrom(file, "SELECT repo, id, date, type, status, summary, ref, row_md FROM tickets ORDER BY repo, ordinal",
                r => (Repo: r.GetString(0), Row: r.IsDBNull(7) ? StoryFile.FormatRow(ReadTicket(r, 1)) : r.GetString(7)))
            .ToLookup(t => t.Repo, t => t.Row, StringComparer.Ordinal);
        var pages = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var m in meta)
        {
            var mine = blocks[m.Name].ToList();
            pages[m.Name] = StoryDocument.Encode(StoryDocument.Join(mine.Select(b => b.Text), rows[m.Name].ToList(), mine.Select(b => b.Kind), m.Trailing), m.Bom, m.Crlf);
        }
        return pages;
    }

    // ── Tickets ─────────────────────────────────────────────────────────────

    /// <summary>Every repo in the database: name and code.</summary>
    public IReadOnlyList<(string Name, string Code)> Repos() =>
        [.. Rows("SELECT name, code FROM repos ORDER BY name COLLATE NOCASE", r => (r.GetString(0), r.GetString(1)))];

    /// <summary>Tickets (with their repo name), optionally for one repo, in repo then log order.</summary>
    public IReadOnlyList<(string Repo, Ticket Ticket)> Tickets(string? repo = null) =>
        [.. Rows("SELECT repo, id, date, type, status, summary, ref FROM tickets" + (repo is null ? "" : " WHERE repo = " + RepoNamed("$r")) +
                 " ORDER BY repo COLLATE NOCASE, ordinal",
            r => (r.GetString(0), ReadTicket(r, 1)), ("$r", repo))];

    /// <summary>The stored name of the repo parameter <paramref name="p"/> names in any case, as a subquery: the repos table is
    /// small, and a column compared with it stays a seek where comparing that column case-insensitively would scan (M.TIX-T412).</summary>
    internal static string RepoNamed(string p) => $"(SELECT name FROM repos WHERE name = {p} COLLATE NOCASE)";

    /// <summary><paramref name="column"/> equal to the ID parameter <paramref name="p"/> as given or upper-cased: ticket IDs are
    /// stored upper-case, and a binary-collated key compared this way stays a seek (M.TIX-T412).</summary>
    internal static string IdIs(string column, string p) => $"{column} IN ({p}, UPPER({p}))";

    /// <summary>The ticket with <paramref name="id"/>, or the one a former ID was reassigned to; null if neither.</summary>
    public (string Repo, Ticket Ticket)? Ticket(string id)
    {
        (string, Ticket)? Lookup(string key) =>
            Rows("SELECT repo, id, date, type, status, summary, ref FROM tickets WHERE " + IdIs("id", "$id"),
                r => (r.GetString(0), ReadTicket(r, 1)), ("$id", key))
                .Cast<(string, Ticket)?>().FirstOrDefault();
        return Lookup(id) ?? (CurrentId(id) is var current && !current.Equals(id, StringComparison.OrdinalIgnoreCase) ? Lookup(current) : null);
    }

    /// <summary>The ticket in the six columns id, date, type, status, summary, ref starting at <paramref name="at"/>.</summary>
    private static Ticket ReadTicket(DbDataReader r, int at) =>
        new(r.GetString(at), r.GetString(at + 1), r.GetString(at + 2), r.GetString(at + 3), r.GetString(at + 4), r.GetString(at + 5));

    /// <summary>
    /// Adds a ticket to <paramref name="repo"/> with the next free number (never reusing a gap), atomically; a
    /// <c>description</c> is its markdown description (M.TIX-T73), kept apart from the one-line summary, none when blank; a
    /// <c>name</c> its short friendly name (M.TIX-T313), none when blank.
    /// </summary>
    public Ticket Add(string repo, string type, string status, string summary, string reference, string? date = null, string? description = null, string? name = null)
    {
        if (!TicketRules.Types.Contains(type)) throw new ArgumentException($"Unknown type '{type}' (expected {string.Join("/", TicketRules.Types)}).", nameof(type));
        if (!TicketRules.Statuses.Contains(status)) throw new ArgumentException($"Unknown status '{status}' (expected {string.Join("/", TicketRules.Statuses)}).", nameof(status));
        if (string.IsNullOrWhiteSpace(summary)) throw new ArgumentException("A ticket needs a summary.", nameof(summary));
        var friendly = NormalizeName(name); // checked before anything is written (M.TIX-T313)

        // One write transaction (SQLite's BEGIN IMMEDIATE, SQL Server's write lock): the next number is read inside it, so two
        // agents adding a ticket at once never take the same one. Every command below joins it, and it joins the caller's
        // when inside one (a roll-up filing a membrane, M.TIX-T797).
        Ticket added = null!;
        InWrite(() => added = AddCore(repo, type, status, summary, reference, date, description, friendly));
        return added;
    }

    private Ticket AddCore(string repo, string type, string status, string summary, string reference, string? date, string? description, string? friendly)
    {
        var (repoName, code) = FindRepoRow(repo)
            ?? throw new InvalidOperationException($"{repo} isn't in the ticket database; run 'tickets db migrate' (or 'tickets repos rollout tickets --apply').");
        var next = (long)(Scalar("SELECT COALESCE(MAX(number), 0) + 1 FROM tickets WHERE repo = $r", null, ("$r", repoName)) ?? 1L);
        var ordinal = (long)(Scalar("SELECT COALESCE(MAX(ordinal), -1) + 1 FROM tickets WHERE repo = $r", null, ("$r", repoName)) ?? 0L);
        var t = new Ticket($"{code}-T{next}", date ?? TicketRules.Today(), type, status, summary.Trim(), string.IsNullOrWhiteSpace(reference) ? "—" : reference.Trim());
        Exec("INSERT INTO tickets (id, repo, number, date, type, status, summary, ref, ordinal) VALUES ($id, $r, $n, $d, $ty, $st, $su, $ref, $o)", null,
            ("$id", t.Id), ("$r", repoName), ("$n", next), ("$d", t.Date), ("$ty", t.Type), ("$st", t.Status), ("$su", t.Summary), ("$ref", t.Ref), ("$o", ordinal));
        Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'created', NULL, $st)", null, ("$id", t.Id), ("$st", t.Status));
        if (NormalizeDescription(description) is { } body) SaveDescription(t.Id, body);
        if (friendly is not null) SetNameCore(t.Id, friendly, null);
        // Linked to the ticket as it's known now: a former (reassigned) ID resolves, but a link stored under it would dangle.
        foreach (Match m in BlockedBy().Matches(t.Summary))
            if (Ticket(m.Groups["id"].Value) is { } req && !string.Equals(req.Ticket.Id, t.Id, StringComparison.OrdinalIgnoreCase))
                AddLinkCore(t.Id, req.Ticket.Id, "requires", "blocked by in summary");
        return t;
    }

    /// <summary>
    /// Files a skeleton membrane story under <paramref name="containerId"/> (M.TIX-T551, moved here from
    /// <c>tickets membranes --apply</c> by M.TIX-T797 so a roll-up files it too), in one write transaction that joins the
    /// caller's: level:story, label <see cref="Membranes.Label"/>, part-of the container, requiring each of
    /// <paramref name="requires"/>. It's filed open and, like any new ticket, proposed: dispatch picks it up once the owner
    /// approves it. The agent who works it rewrites the summary to say which parts meet and how.
    /// </summary>
    public Ticket FileMembrane(string repo, string containerId, string summary, string name, IEnumerable<string> requires)
    {
        Ticket t = null!;
        InWrite(() =>
        {
            t = Add(repo, "feature", TicketRules.Open, summary, "", name: name);
            // The membrane is brand new, so nothing links to it yet and none of its links can close a cycle: they go straight
            // in, skipping AddLink's whole-graph cycle check. That check loads every ticket once per link, which inside a
            // roll-up's write transaction held the shared database for minutes and timed out every other writer (M.TIX-T803).
            LinkNew(t.Id, CurrentId(containerId.Trim()), PartOf);
            SetLevel(t.Id, LevelStory);
            AddLabels(t.Id, [Membranes.Label]);
            foreach (var p in requires.Select(r => CurrentId(r.Trim())).Distinct(StringComparer.OrdinalIgnoreCase))
                LinkNew(t.Id, p, RequiresKind);
        });
        return t;
    }

    /// <summary>
    /// Moves a ticket to closed or wont-do, setting Ref when one is given. Any ticket closes, approved or not: finished
    /// work is closed when it's done (M.TIX-T253 removed M.TIX-T229's approval gate).
    /// </summary>
    public Ticket Close(string id, string status = TicketRules.Closed, string? reference = null, MeshFence? fence = null) =>
        CloseTree(id, status, reference, fence: fence).Closed.First(t => string.Equals(t.Id, Ticket(id)?.Ticket.Id ?? id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The ref a parent closed by <see cref="RollUp"/> gets (M.TIX-T364).</summary>
    public const string ChildrenDoneRef = "children done";

    /// <summary>The history field a roll-up close writes on the parent, naming the child whose close triggered it (M.TIX-T366).</summary>
    public const string RollUpEvent = "rollup";

    /// <summary>The history field recorded when a roll-up is withheld for want of a membrane (M.TIX-T630).</summary>
    public const string MembraneMissingEvent = "membrane-missing";

    /// <summary>The label that marks a container as awaiting an owner decision (M.TIX-T668), e.g. a single-feature
    /// epic `tickets plan check` flagged to fold or plan further: a roll-up never closes past it on its own.</summary>
    public const string OwnerDecisionLabel = "owner-decision";

    /// <summary>The history field recorded when a roll-up is withheld because `tickets plan check` currently flags
    /// the container, or it carries <see cref="OwnerDecisionLabel"/> (M.TIX-T668).</summary>
    public const string PlanFlaggedEvent = "plan-flagged";

    /// <summary>The history field recorded when a roll-up is withheld because the container itself still requires
    /// an open ticket (M.TIX-T676), naming the still-open requires link.</summary>
    public const string RequiresOpenEvent = "requires-open";

    /// <summary>The history field naming who closed a ticket (M.TIX-T618): <see cref="TicketWork.Identity"/> of whoever
    /// <see cref="Work"/> had working it (its role, subagent id and model, M.TIX-T537, alongside its session or login),
    /// or <see cref="OwnerCloser"/> when nobody was.</summary>
    public const string ClosedByEvent = "closedBy";

    /// <summary>What <see cref="ClosedByEvent"/> says closed a ticket nobody was recorded working (M.TIX-T618): the owner
    /// closing it by hand, not a dispatched agent session.</summary>
    public const string OwnerCloser = "owner";

    /// <summary>A feature or epic <see cref="RollUp"/> left open because the pyramid order isn't met yet (M.TIX-T630): its
    /// <paramref name="Id"/> and why, e.g. a closed membrane still missing among its parts.</summary>
    public sealed record WithheldRollUp(string Id, string Reason);

    /// <summary>
    /// Closes <paramref name="id"/> as <see cref="Close"/> does, in one write transaction, and returns every ticket it closed
    /// (M.TIX-T364): with <paramref name="withChildren"/> its open part-of descendants first (deepest first, each with the same
    /// status and ref), then the ticket, then each open parent whose last open child that was, closed with ref
    /// <see cref="ChildrenDoneRef"/> (wont-do when none of its children closed as closed), all the way up. Milestones (MS-n)
    /// are never closed this way. An open ticket that still has open part-of children is refused unless
    /// <paramref name="withChildren"/>: an epic/feature/story can't finish before its parts. A feature or epic with two or
    /// more (non-wont-do) parts never rolls up without a membrane among them (M.TIX-T630, pyramid order enforced, not just
    /// checked): it's returned in <c>Withheld</c> instead, and stays open. With a <paramref name="fence"/> and the database on
    /// its SQL Server instance, the mesh claim of every ticket it closes (descendants and roll-ups too, M.TIX-T738) is checked
    /// in the same transaction and the whole close is refused if any is held by anyone but this caller (M.ORCH-T2584, see
    /// <see cref="MeshFence"/>).
    /// </summary>
    public (IReadOnlyList<Ticket> Closed, IReadOnlyList<WithheldRollUp> Withheld) CloseTree(string id, string status = TicketRules.Closed, string? reference = null, bool withChildren = false, MeshFence? fence = null)
    {
        if (status is not (TicketRules.Closed or TicketRules.WontDo))
            throw new ArgumentException($"Close to '{TicketRules.Closed}' or '{TicketRules.WontDo}', not '{status}'.", nameof(status));
        var closed = new List<Ticket>();
        var withheld = new List<WithheldRollUp>();
        InWrite(() =>
        {
            var t = Ticket(id)?.Ticket ?? throw new KeyNotFoundException($"No ticket {id}.");
            if (t.Status == TicketRules.Open)
            {
                var open = OpenChildren(t.Id);
                if (open.Count > 0 && !withChildren)
                    throw new InvalidOperationException(
                        $"{t.Id} still has {open.Count} open part-of {(open.Count == 1 ? "child" : "children")}: {string.Join(", ", open)}. " +
                        "Close them first, or pass --with-children to close them too.");
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { t.Id };
                foreach (var child in open) CloseDescendants(child, status, reference, visited, closed);
            }
            closed.Add(CloseOne(t, status, reference));
            RollUp(t.Id, closed, withheld);
            CheckMeshClaims(t.Id, closed.Select(c => c.Id), fence);
        });
        return (closed, withheld);
    }

    /// <summary>Throws, rolling the whole write back, when <paramref name="fence"/> refuses this caller's close of any of
    /// <paramref name="ids"/>, the tickets closing <paramref name="root"/> closed (M.TIX-T738): one round trip in the write
    /// transaction for them all, their claim rows locked until the close commits. No fence, or the ticket database on another
    /// instance than the mesh's: no check.</summary>
    private void CheckMeshClaims(string root, IEnumerable<string> ids, MeshFence? fence)
    {
        if (fence is null || server is null || !fence.Fences(server.ConnectionString)) return;
        var all = ids.Select(i => i.ToUpperInvariant()).Distinct().ToList();
        var callerCli = new Lazy<int?>(MeshFence.CallingCli);
        // SQL Server takes at most 2100 parameters a request, so a close of over 1000 tickets takes more than one round trip.
        foreach (var chunk in all.Chunk(1000))
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = fence.CheckSql(chunk.Length);
            cmd.Transaction = ambient;
            for (var i = 0; i < chunk.Length; i++)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@ticket" + i;
                p.Value = chunk[i];
                cmd.Parameters.Add(p);
            }
            var refusals = new List<string>();
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    var ticket = r.GetString(0);
                    var refusal = fence.Refusal(ticket, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2),
                        r.IsDBNull(3) ? null : r.GetString(3), () => callerCli.Value);
                    if (refusal is not null)
                        refusals.Add(string.Equals(ticket, root, StringComparison.OrdinalIgnoreCase) ? refusal : $"Closing {root} would also close {ticket}: {refusal}");
                }
            if (refusals.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, refusals));
        }
    }

    /// <summary>Closes <paramref name="id"/>'s open part-of descendants, deepest first, then <paramref name="id"/> itself.</summary>
    private void CloseDescendants(string id, string status, string? reference, HashSet<string> visited, List<Ticket> closed)
    {
        if (!visited.Add(id) || Ticket(id)?.Ticket is not { Status: TicketRules.Open } t) return;
        foreach (var child in OpenChildren(t.Id)) CloseDescendants(child, status, reference, visited, closed);
        closed.Add(CloseOne(t, status, reference));
    }

    /// <summary>Closes each open, non-milestone parent of <paramref name="id"/> that has no open part-of children left, then its parents.</summary>
    private void RollUp(string id, List<Ticket> closed, List<WithheldRollUp> withheld)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
        var pending = new Queue<string>([id]);
        while (pending.TryDequeue(out var child))
            foreach (var parentId in Rows("SELECT to_id FROM links WHERE " + IdIs("from_id", "$id") + " AND kind = 'part-of'", r => r.GetString(0), ("$id", child)))
            {
                if (IsMilestoneId(parentId) || !visited.Add(parentId)) continue;
                if (Ticket(parentId)?.Ticket is not { Status: TicketRules.Open } parent || OpenChildren(parent.Id).Count > 0) continue;
                // A continuous ticket (a standing sweep or loop) outlives any batch of its children (M.TIX-T372).
                var labels = Labels(parent.Id);
                if (labels.Contains(ContinuousLabel, StringComparer.Ordinal)) continue;
                // A ticket gated on tests stays open for its test run once its children are done (M.TIX-T411).
                if (labels.Contains(GateTestsLabel, StringComparer.Ordinal))
                {
                    Event(parent.Id, WaitingEvent, null, "children done, waiting for tests");
                    continue;
                }
                // A container's own requires links are a different kind of unfinished work than its part-of children
                // (M.TIX-T676): its children can all be done while it still requires something else still open, so it
                // waits on that too before rolling up.
                var openRequires = OpenRequires(parent.Id);
                if (openRequires.Count > 0)
                {
                    var reason = $"still requires {string.Join(", ", openRequires)}, open";
                    Event(parent.Id, RequiresOpenEvent, null, reason);
                    withheld.Add(new WithheldRollUp(parent.Id, reason));
                    continue;
                }
                var level = Level(parent.Id);
                if (level is LevelFeature or LevelEpic)
                {
                    // A container the owner marked for a decision - by hand, or because `tickets plan check` flagged
                    // it - never rolls up on its own; it stays open until they settle it (M.TIX-T668).
                    if (labels.Contains(OwnerDecisionLabel, StringComparer.OrdinalIgnoreCase))
                    {
                        var reason = "owner-decision label set, waiting for the owner";
                        Event(parent.Id, PlanFlaggedEvent, null, reason);
                        withheld.Add(new WithheldRollUp(parent.Id, reason));
                        continue;
                    }
                    var parts = PartsOf(parent.Id);
                    var joined = parts.Where(p => Membranes.IsPart(p.Status, p.Title)).ToList();
                    // An epic with a single part is exactly what `tickets plan check` flags as single-feature-epic
                    // (M.TIX-T668): fold it into its feature, or plan the rest, before it closes past that choice. Its
                    // "Polish and release" feature isn't a part, so it's counted the way the membrane check below counts.
                    if (level == LevelEpic && parts.Count > 0 && joined.Count <= 1)
                    {
                        var reason = "single part: fold it into its feature, or plan the rest (tickets plan check)";
                        Event(parent.Id, PlanFlaggedEvent, null, reason);
                        withheld.Add(new WithheldRollUp(parent.Id, reason));
                        continue;
                    }
                    // A feature or epic with two or more parts (wont-do ones aside) needs a membrane among them - the story
                    // that wires its siblings together - before it rolls up closed; the pyramid is enforced, not just checked
                    // by `tickets plan check` (M.TIX-T630). A single-part container, or one below feature level, needs none.
                    // Its parts are the ones Membranes.Missing counts (M.TIX-T797), and the missing membrane is filed here
                    // and now, requiring them, so the container waits on it like any other open part and rolls up when it
                    // closes. Never a second one: a wont-do membrane already under it is left for the owner.
                    if (Membranes.Lacks([.. joined.Select(p => p.Labels)]))
                    {
                        var reason = $"{joined.Count} parts closed, no membrane among them";
                        if (!HasWontDoMembrane(parent.Id))
                        {
                            var container = new PlanTicket(Ticket(parent.Id)!.Value.Repo, parent.Id, Name(parent.Id), parent.Status, parent.Summary, parent.Ref, labels, level, null);
                            var m = new MissingMembrane(container, []);
                            // A failed auto-file must not fail the user's own close: it's rolled back to this savepoint
                            // and only noted in the reason.
                            const string savepoint = "file_membrane";
                            ambient!.Save(savepoint);
                            try
                            {
                                reason += $"; filed membrane {FileMembrane(container.Repo, parent.Id, m.Summary, m.Name, joined.Select(p => p.Id)).Id}";
                                ambient.Release(savepoint);
                            }
                            catch (Exception e)
                            {
                                ambient.Rollback(savepoint);
                                reason += $"; filing its membrane failed: {e.Message}";
                            }
                        }
                        Event(parent.Id, MembraneMissingEvent, null, reason);
                        withheld.Add(new WithheldRollUp(parent.Id, reason));
                        continue;
                    }
                }
                var anyDone = Scalar("SELECT 1 FROM links l JOIN tickets c ON c.id = l.from_id WHERE " + IdIs("l.to_id", "$id") + " " +
                                     "AND l.kind = 'part-of' AND c.status = $s", null, ("$id", parent.Id), ("$s", TicketRules.Closed)) is not null;
                closed.Add(CloseOne(parent, anyDone ? TicketRules.Closed : TicketRules.WontDo, ChildrenDoneRef));
                // Which child's close rolled it up (M.TIX-T366), so undoing that close reopens it too.
                Event(parent.Id, RollUpEvent, null, child);
                pending.Enqueue(parent.Id);
            }
    }

    /// <summary>The IDs of <paramref name="id"/>'s open part-of children.</summary>
    private List<string> OpenChildren(string id) =>
        Rows("SELECT c.id FROM links l JOIN tickets c ON c.id = l.from_id WHERE " + IdIs("l.to_id", "$id") + " AND l.kind = 'part-of' " +
             "AND c.status = $s ORDER BY c.id", r => r.GetString(0), ("$id", id), ("$s", TicketRules.Open));

    /// <summary>The IDs <paramref name="id"/> itself still requires that are still open (M.TIX-T676): a roll-up checks
    /// these the same lightweight, by-id way <see cref="OpenChildren"/> checks part-of children, rather than building
    /// the whole-repo <see cref="TicketGraph"/>.</summary>
    private List<string> OpenRequires(string id) =>
        Rows("SELECT r.id FROM links l JOIN tickets r ON r.id = l.to_id WHERE " + IdIs("l.from_id", "$id") + " AND l.kind = $k " +
             "AND r.status = $s ORDER BY r.id", r => r.GetString(0), ("$id", id), ("$k", RequiresKind), ("$s", TicketRules.Open));

    /// <summary>
    /// <paramref name="id"/>'s "parts" (M.TIX-T630): its part-of children that aren't wont-do, with their titles (name, else
    /// summary) and labels; <see cref="Membranes.IsPart"/> narrows them to the set <see cref="Membranes.Missing"/> counts,
    /// by id instead of a whole-repo <c>PlanTicket</c> listing.
    /// </summary>
    private List<(string Id, string Status, string Title, IReadOnlyList<string> Labels)> PartsOf(string id) =>
        [.. Rows("SELECT c.id, c.status, c.summary FROM links l JOIN tickets c ON c.id = l.from_id WHERE " + IdIs("l.to_id", "$id") + " AND l.kind = 'part-of' " +
                 "AND c.status != $s ORDER BY c.id", r => (r.GetString(0), r.GetString(1), r.GetString(2)), ("$id", id), ("$s", TicketRules.WontDo))
            .Select(c => (c.Item1, c.Item2, Name(c.Item1) is { Length: > 0 } n ? n : c.Item3, Labels(c.Item1)))];

    /// <summary>Whether a wont-do membrane already sits under <paramref name="id"/>: roll-up then files no second one (M.TIX-T797).</summary>
    private bool HasWontDoMembrane(string id) =>
        Rows("SELECT c.id FROM links l JOIN tickets c ON c.id = l.from_id WHERE " + IdIs("l.to_id", "$id") + " AND l.kind = 'part-of' " +
             "AND c.status = $s", r => r.GetString(0), ("$id", id), ("$s", TicketRules.WontDo))
            .Any(c => Labels(c).Contains(Membranes.Label, StringComparer.OrdinalIgnoreCase));

    private Ticket CloseOne(Ticket t, string status, string? reference)
    {
        var updated = t with { Status = status, Ref = string.IsNullOrWhiteSpace(reference) ? t.Ref : reference.Trim() };
        Exec("UPDATE tickets SET status = $s, ref = $ref WHERE id = $id", null, ("$s", updated.Status), ("$ref", updated.Ref), ("$id", t.Id));
        // M.TIX-T618: who closed it, so a close by an agent (the session or login ticket_work had it working, with its
        // role/subagent/model when known, M.TIX-T537) can be told from a close by the owner (nobody recorded working it).
        var work = Work(t.Id);
        Event(t.Id, ClosedByEvent, null, closingAs ?? work.Identity ?? OwnerCloser);
        return updated;
    }

    /// <summary>
    /// Sets a ticket's Ref (its test, commit or story) without changing its status; the change is recorded in its history
    /// like any other ref change.
    /// </summary>
    public Ticket SetRef(string id, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ArgumentException("A ref can't be empty: name a test, commit or story.", nameof(reference));
        var t = Ticket(id)?.Ticket ?? throw new KeyNotFoundException($"No ticket {id}.");
        var updated = t with { Ref = reference.Trim() };
        if (updated.Ref != t.Ref) Exec("UPDATE tickets SET ref = $ref WHERE id = $id", null, ("$ref", updated.Ref), ("$id", t.Id));
        return updated;
    }

    /// <summary>
    /// Corrects a ticket's type to one of <see cref="TicketRules.Types"/>, the one sanctioned exception to append-only
    /// (for rows that predate the vocabulary, like 'bugfix'): the append-only trigger is lifted for this one update only,
    /// and the change is recorded in the ticket's history with <paramref name="reason"/>.
    /// </summary>
    public Ticket CorrectType(string id, string type, string reason)
    {
        if (!TicketRules.Types.Contains(type)) throw new ArgumentException($"Unknown type '{type}' (expected {string.Join("/", TicketRules.Types)}).", nameof(type));
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A correction needs a reason.", nameof(reason));
        var t = Ticket(id)?.Ticket ?? throw new KeyNotFoundException($"No ticket {id}.");
        if (t.Type == type) return t;
        RequireSchemaRights("Correcting a ticket's type");
        using (var tx = Begin())
        {
            Exec("DROP TRIGGER tickets_append_only", tx);
            Exec("UPDATE tickets SET type = $ty, row_md = NULL WHERE id = $id", tx, ("$ty", type), ("$id", t.Id));
            Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'type', $o, $n)", tx,
                ("$id", t.Id), ("$o", t.Type), ("$n", $"{type} (corrected: {reason.Trim()})"));
            EnsureSchema(tx); // the trigger comes straight back, before commit, so no other connection ever sees it missing
            tx.Commit();
        }
        return t with { Type = type };
    }

    /// <summary>
    /// Rewords a ticket's one-line summary (M.TIX-T73), a sanctioned exception to append-only like <see cref="CorrectType"/>:
    /// the append-only trigger is lifted for this one update only, and the change is recorded in the ticket's history as a
    /// 'summary' event (the old wording kept as its old value) with <paramref name="reason"/>. A "blocked by X-T1" the new
    /// wording adds is linked, as <see cref="Add"/> does.
    /// </summary>
    public Ticket CorrectSummary(string id, string summary, string reason)
    {
        if (string.IsNullOrWhiteSpace(summary)) throw new ArgumentException("A ticket needs a summary.", nameof(summary));
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A correction needs a reason.", nameof(reason));
        summary = OneLine(summary);
        var t = Ticket(id)?.Ticket ?? throw new KeyNotFoundException($"No ticket {id}.");
        if (t.Summary == summary) return t;
        RequireSchemaRights("Rewording a ticket's summary");
        using (var tx = Begin())
        {
            Exec("DROP TRIGGER IF EXISTS tickets_append_only", tx);
            Exec("UPDATE tickets SET summary = $su, row_md = NULL WHERE id = $id", tx, ("$su", summary), ("$id", t.Id));
            Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'summary', $o, $n)", tx,
                ("$id", t.Id), ("$o", t.Summary), ("$n", $"{summary} (corrected: {reason.Trim()})"));
            foreach (Match m in BlockedBy().Matches(summary))
                // Never closing a requires cycle (AddLink refuses one): both tickets would wait on each other forever.
                if (Ticket(m.Groups["id"].Value) is { } req && !string.Equals(req.Ticket.Id, t.Id, StringComparison.OrdinalIgnoreCase)
                    && !Requires(req.Ticket.Id, transitive: true).Contains(t.Id, StringComparer.OrdinalIgnoreCase))
                    AddLinkCore(t.Id, req.Ticket.Id, "requires", "blocked by in summary");
            EnsureSchema(tx); // the trigger comes straight back, before commit, so no other connection ever sees it missing
            tx.Commit();
        }
        return t with { Summary = summary };
    }

    // ── Descriptions (M.TIX-T73) ────────────────────────────────────────────

    /// <summary>A ticket's markdown description (found by a former ID too); null when it has none.</summary>
    public string? Description(string id) =>
        Rows("SELECT body FROM ticket_descriptions WHERE ticket_id = $id COLLATE NOCASE", r => r.GetString(0), ("$id", CurrentId(id.Trim()))).FirstOrDefault();

    /// <summary>
    /// Sets (or, with a blank <paramref name="body"/>, removes) a ticket's markdown description. Unlike the summary it's not
    /// append-only, but every change is history: a 'description' event with the old and new text. Returns false when nothing
    /// changed.
    /// </summary>
    public bool SetDescription(string id, string? body)
    {
        var text = NormalizeDescription(body);
        var t = Ticket(id)?.Ticket ?? throw new KeyNotFoundException($"No ticket {id}.");
        using var tx = Begin();
        var old = Rows("SELECT body FROM ticket_descriptions WHERE ticket_id = $id COLLATE NOCASE", tx, r => r.GetString(0), ("$id", t.Id)).FirstOrDefault();
        if (old == text) return false;
        if (text is null) Exec("DELETE FROM ticket_descriptions WHERE ticket_id = $id", tx, ("$id", t.Id));
        else SaveDescription(t.Id, text, tx);
        Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'description', $o, $n)", tx,
            ("$id", t.Id), ("$o", old), ("$n", text));
        tx.Commit();
        return true;
    }

    private void SaveDescription(string id, string body, DbTransaction? tx = null) =>
        Exec(server is null
                ? "INSERT INTO ticket_descriptions (ticket_id, body, updated) VALUES ($id, $b, strftime('%Y-%m-%dT%H:%M:%SZ', 'now')) " +
                  "ON CONFLICT (ticket_id) DO UPDATE SET body = excluded.body, updated = excluded.updated"
                : "UPDATE ticket_descriptions SET body = $b, updated = strftime('%Y-%m-%dT%H:%M:%SZ', 'now') WHERE ticket_id = $id; " +
                  "IF @@ROWCOUNT = 0 INSERT INTO ticket_descriptions (ticket_id, body, updated) VALUES ($id, $b, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))",
            tx, ("$id", id), ("$b", body));

    /// <summary>A description as stored: LF line ends, no trailing whitespace; null when blank.</summary>
    internal static string? NormalizeDescription(string? body) =>
        body?.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd() is { Length: > 0 } s && s.Trim().Length > 0 ? s : null;

    /// <summary>A ticket's history, oldest first.</summary>
    public IReadOnlyList<TicketEvent> History(string id) =>
        [.. Rows("SELECT ticket_id, at, field, old, new FROM ticket_events WHERE " + IdIs("ticket_id", "$id") + " ORDER BY seq",
            r => new TicketEvent(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)), ("$id", id))];

    /// <summary>Every ticket's <c>created</c> and <c>status</c> history, oldest first: what <see cref="TicketStats"/> reads (M.TIX-T86).</summary>
    public IReadOnlyList<TicketEvent> StatusHistory() =>
        [.. Rows("SELECT ticket_id, at, field, old, new FROM ticket_events WHERE field IN ('created', 'status') ORDER BY seq",
            r => new TicketEvent(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)))];

    // ── Repo rename ─────────────────────────────────────────────────────────

    /// <summary>
    /// Renames a repo's folder-name key everywhere the database keys by it (repos, blocks, epics, stories,
    /// backlog_items, tickets.repo), in one transaction, after backing up the database file. Ticket IDs, codes,
    /// dates, types and summaries never change — this is the other sanctioned exception to the tickets append-only
    /// guard (alongside <see cref="CorrectType"/>), lifted for this update only. The old name is kept forever in
    /// <see cref="RepoRenames"/>, and every one of the repo's tickets gets a 'repo' history entry, so the repo and
    /// each of its tickets can always be traced back to where they started. Never touches anything on disk.
    /// </summary>
    public RenameResult RenameRepo(string oldName, string newName, string reason)
    {
        if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("A rename needs a new name.", nameof(newName));
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A rename needs a reason.", nameof(reason));
        var (name, _) = RepoRow(oldName);
        newName = newName.Trim();
        if (name.Equals(newName, StringComparison.Ordinal)) throw new InvalidOperationException($"{name} is already named that.");
        if (Scalar("SELECT 1 FROM repos WHERE name = $n COLLATE NOCASE", null, ("$n", newName)) is not null)
            throw new InvalidOperationException($"A repo named '{newName}' already exists.");

        RequireSchemaRights("Renaming a repo");
        var backup = Backup();

        // SQLite turns its keys off outside the transaction (the pragma does nothing inside one); SQL Server holds its checks off
        // inside it and checks every row again before it commits.
        if (server is null) Exec("PRAGMA foreign_keys = OFF;");
        int ticketsMoved;
        try
        {
            using (var tx = Begin())
            {
                if (server is not null) DeferForeignKeys(tx);
                Exec("DROP TRIGGER IF EXISTS tickets_append_only", tx);
                Exec("UPDATE repos SET name = $n WHERE name = $o", tx, ("$n", newName), ("$o", name));
                foreach (var table in new[] { "blocks", "epics", "stories", "backlog_items", "tickets", "milestone_repos" })
                    Exec($"UPDATE {table} SET repo = $n WHERE repo = $o", tx, ("$n", newName), ("$o", name));
                RenameInPage(name, newName, tx);
                Exec("INSERT INTO repo_renames (old_name, new_name, at, reason) VALUES ($o, $n, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), $reason)", tx,
                    ("$o", name), ("$n", newName), ("$reason", reason.Trim()));
                // Read the moved tickets inside the same transaction, after the UPDATE above: reading them earlier
                // (before the backup and the transaction even opened) raced any concurrent `ticket new` against this
                // repo, which would get silently renamed with no 'repo' history row and an undercounted TicketsMoved.
                var ticketIds = Rows("SELECT id FROM tickets WHERE repo = $n", tx, r => r.GetString(0), ("$n", newName)).ToList();
                foreach (var id in ticketIds)
                    Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'repo', $o, $n)", tx,
                        ("$id", id), ("$o", name), ("$n", newName));
                ticketsMoved = ticketIds.Count;
                CheckForeignKeys(tx);
                EnsureSchema(tx); // the trigger comes straight back, before commit, so no other connection ever sees it missing
                tx.Commit();
            }
        }
        finally { if (server is null) Exec("PRAGMA foreign_keys = ON;"); }
        return new RenameResult(newName, ticketsMoved, backup);
    }

    // The page names its repo too: front matter's "project: <name>", the "# <name> — User Stories" title,
    // and the raw header block they're rendered from. Only those exact spots change; any other mention of the
    // old name (a ticket summary, a story) is history and stays as written.
    private void RenameInPage(string oldName, string newName, DbTransaction tx)
    {
        string Rewrite(string text) => text
            .Replace($"\nproject: {oldName}\n", $"\nproject: {newName}\n", StringComparison.Ordinal)
            .Replace($"\n# {oldName} ", $"\n# {newName} ", StringComparison.Ordinal);
        string RewriteFrontMatter(string fm) => Rewrite($"\n{fm}\n")[1..^1];

        var row = Rows("SELECT project, title, front_matter FROM repos WHERE name = $n", tx,
            r => (Project: r.IsDBNull(0) ? null : r.GetString(0), Title: r.IsDBNull(1) ? null : r.GetString(1), FrontMatter: r.GetString(2)), ("$n", newName)).Single();
        var title = row.Title is { } t && t.StartsWith(oldName + " ", StringComparison.Ordinal) ? newName + t[oldName.Length..] : row.Title;
        Exec("UPDATE repos SET project = $p, title = $t, front_matter = $fm WHERE name = $n", tx,
            ("$p", row.Project == oldName ? newName : row.Project), ("$t", title), ("$fm", RewriteFrontMatter(row.FrontMatter)), ("$n", newName));

        var raw = Rows("SELECT ordinal, text FROM blocks WHERE repo = $n AND kind = 'raw'", tx, r => (Ordinal: Convert.ToInt32(r.GetValue(0), CultureInfo.InvariantCulture), Text: r.GetString(1)), ("$n", newName)).ToList();
        foreach (var (ordinal, text) in raw)
        {
            var rewritten = Rewrite("\n" + text)[1..];
            if (rewritten != text)
                Exec("UPDATE blocks SET text = $t WHERE repo = $n AND ordinal = $o", tx, ("$t", rewritten), ("$n", newName), ("$o", ordinal));
        }
    }

    /// <summary>Every rename on record, oldest first; optionally only those touching <paramref name="name"/> (as old or new).</summary>
    public IReadOnlyList<RepoRename> RepoRenames(string? name = null) =>
        [.. Rows("SELECT old_name, new_name, at, reason FROM repo_renames WHERE $n IS NULL OR old_name = $n COLLATE NOCASE OR new_name = $n COLLATE NOCASE ORDER BY seq",
            r => new RepoRename(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), ("$n", name))];

    /// <summary>Follows the rename chain from a former repo name to its current one; null if <paramref name="name"/> was never a repo's name.</summary>
    private string? ResolveRenamedName(string name)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        var cur = name;
        while (true)
        {
            var next = Rows("SELECT new_name FROM repo_renames WHERE old_name = $o COLLATE NOCASE ORDER BY seq DESC LIMIT 1", r => r.GetString(0), ("$o", cur)).FirstOrDefault();
            if (next is null || !seen.Add(next)) return seen.Count > 1 ? cur : null;
            cur = next;
        }
    }

    // ── Links ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Links <paramref name="from"/> to <paramref name="to"/>; <c>requires</c> makes <paramref name="to"/> a prerequisite, <c>part-of</c>
    /// makes it the parent. An inverse kind or alias (<c>required-by</c>, <c>parent-of</c>, <c>contains</c>, <c>child-of</c>, …;
    /// <see cref="ResolveLinkKind"/>) is stored as its kind with the ends swapped (M.TIX-T314). Both ends must name a ticket, story
    /// or epic (in any repo), and a link that would close a <c>requires</c> or <c>part-of</c> cycle is refused with the cycle's path.
    /// A milestone (M.TIX-T335) is only ever the parent end of a <c>part-of</c> link, and only while it's neither reached nor dropped.
    /// Its scope is locked once it's active (M.TIX-T347): a link to an active or accepting milestone isn't made but recorded as
    /// a pending addition for its owner to approve (<see cref="ApproveMilestoneAddition"/>), and this returns false; true
    /// when the link is there.
    /// </summary>
    public bool AddLink(string from, string to, string kind, string? note = null) => AddLinkBy(from, to, kind, note, by: null, approvedBy: null);

    /// <summary><see cref="AddLink"/>, naming who proposes an addition to a locked milestone
    /// (<paramref name="by"/>) or the owner who approves it as it's made (<paramref name="approvedBy"/>, which links it at once).</summary>
    private bool AddLinkBy(string from, string to, string kind, string? note, string? by, string? approvedBy)
    {
        // Trim: a CR from a CRLF script would otherwise land in the ID and the link would point at nothing.
        (from, to) = (from.Trim(), to.Trim());
        if (from.Length == 0 || to.Length == 0) throw new ArgumentException("A link needs both ends.");
        // A script that captures a command's merged stdout/stderr (PowerShell's $(...) under 2>&1, say) and passes
        // the whole blob as an ID fails this: the garbage lands in the middle, not just the edges, so the trim above
        // doesn't catch it. Reject it here instead of letting it into the links table, where every report that walks
        // links (ticket verify, db check) would otherwise print it back out (M.TIX-T264).
        if (!LooksLikeAnId(from)) throw new ArgumentException($"'{Truncated(from)}' doesn't look like a ticket, story or epic ID.", nameof(from));
        if (!LooksLikeAnId(to)) throw new ArgumentException($"'{Truncated(to)}' doesn't look like a ticket, story or epic ID.", nameof(to));
        (from, to) = (CurrentId(from), CurrentId(to)); // a former ID links the item it became
        var resolved = ResolveLinkKind(kind) ?? throw new ArgumentException($"Unknown link kind '{kind}' (expected {string.Join(", ", LinkKindWords)}).", nameof(kind));
        kind = resolved.Kind;
        if (resolved.Swap) (from, to) = (to, from);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("An item can't link to itself.");
        // Dangling IDs are refused (M.TIX-T314): a link to nothing would only ever show up as a 'db check' problem.
        foreach (var end in new[] { from, to })
            if (!ItemExists(end)) throw new ArgumentException($"No ticket, story, epic or milestone {end}.", end == from ? nameof(from) : nameof(to));
        if (MilestoneRow(from) is { } parent)
            throw new ArgumentException($"{parent.Id} is a milestone: tickets and epics are part of it ('X part-of {parent.Id}'); it's never the child end of a link.", nameof(from));
        if (MilestoneRow(to) is { } milestone)
        {
            if (kind != PartOf) throw new ArgumentException($"{milestone.Id} is a milestone: only part-of links end at one.", nameof(kind));
            if (!milestone.IsOpen) throw new InvalidOperationException($"{milestone.Id} is {milestone.State}; nothing more joins it.");
            to = milestone.Id;
        }
        if (kind is RequiresKind or PartOf && Graph().Path(kind, to, from) is { } path)
            throw new InvalidOperationException(kind == RequiresKind
                ? $"{to} already (indirectly) requires {from}; that would be a cycle: {string.Join(" → ", path.Append(to))}."
                : $"{to} is already (indirectly) part of {from}; that would be a cycle: {string.Join(" → ", path.Append(to))}.");
        if (MilestoneRow(to) is { IsLocked: true } locked)
        {
            if (Scalar("SELECT 1 FROM links WHERE from_id = $f COLLATE NOCASE AND to_id = $t COLLATE NOCASE AND kind = $k", null, ("$f", from), ("$t", to), ("$k", kind)) is not null)
                return true;
            from = StoredId(from);
            if (string.IsNullOrWhiteSpace(approvedBy)) return ProposeMilestoneAddition(locked.Id, from, by);
            Exec("DELETE FROM milestone_pending WHERE milestone_id = $id AND item = $i", null, ("$id", locked.Id), ("$i", from));
            if (AddLinkCore(from, to, kind, note)) LinkEvent(from, to, kind, added: true);
            MilestoneEvent(locked.Id, "approved", null, $"{from} by {OneLine(approvedBy)}");
            return true;
        }
        // One that waited while the milestone was active and joins now it's planned again (PlanMilestone) stops waiting.
        if (kind == PartOf && IsMilestoneId(to))
            Exec("DELETE FROM milestone_pending WHERE milestone_id = $id AND item = $i", null, ("$id", to), ("$i", StoredId(from)));
        if (AddLinkCore(from, to, kind, note)) LinkEvent(from, to, kind, added: true);
        return true;
    }

    /// <summary>A link from a ticket filed in this same transaction (M.TIX-T803): no cycle check, since nothing links to it yet.</summary>
    private void LinkNew(string from, string to, string kind)
    {
        if (!ItemExists(to)) throw new ArgumentException($"No ticket, story, epic or milestone {to}.", nameof(to));
        if (AddLinkCore(from, to, kind, null)) LinkEvent(from, to, kind, added: true);
    }

    private bool AddLinkCore(string from, string to, string kind, string? note) =>
        Exec("INSERT OR IGNORE INTO links (from_id, to_id, kind, note) VALUES ($f, $t, $k, $n)", null, ("$f", from), ("$t", to), ("$k", kind), ("$n", note)) > 0;

    public bool RemoveLink(string from, string to, string kind)
    {
        (from, to) = (CurrentId(from.Trim()), CurrentId(to.Trim()));
        if (ResolveLinkKind(kind) is { } resolved)
        {
            kind = resolved.Kind;
            if (resolved.Swap) (from, to) = (to, from);
        }
        var removed = Exec("DELETE FROM links WHERE from_id = $f COLLATE NOCASE AND to_id = $t COLLATE NOCASE AND kind = $k", null, ("$f", from), ("$t", to), ("$k", kind)) > 0;
        if (removed) LinkEvent(from, to, kind, added: false);
        return removed;
    }

    /// <summary>
    /// History for a link added or removed (M.TIX-T159), as a <c>link</c> event on each end that is a ticket (a link may end at an epic
    /// or story, which has no ticket row): the FROM ticket's reads "kind other" and the TO ticket's "other kind", set as <c>new</c> when
    /// the link was added and as <c>old</c> when it was removed.
    /// </summary>
    private void LinkEvent(string from, string to, string kind, bool added)
    {
        foreach (var (self, text) in new[] { (from, $"{kind} {to}"), (to, $"{from} {kind}") })
            if (Ticket(self) is { } t)
                Event(t.Ticket.Id, "link", added ? null : text, added ? text : null);
        if (kind == PartOf && MilestoneRow(to) is { } milestone)
            MilestoneEvent(milestone.Id, "member", added ? null : from, added ? from : null);
    }

    /// <summary>Every link touching <paramref name="id"/>, in either direction.</summary>
    public IReadOnlyList<Link> Links(string id) =>
        [.. Rows("SELECT from_id, to_id, kind, note FROM links WHERE " + IdIs("from_id", "$id") + " OR " + IdIs("to_id", "$id") + " ORDER BY kind, from_id, to_id",
            ReadLink, ("$id", id))];

    /// <summary>Every link in the database.</summary>
    public IReadOnlyList<Link> AllLinks() =>
        [.. Rows("SELECT from_id, to_id, kind, note FROM links ORDER BY from_id, kind, to_id", ReadLink)];

    private static Link ReadLink(DbDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3));

    /// <summary>What <paramref name="id"/> requires (directly, or all the way down).</summary>
    public IReadOnlyList<string> Requires(string id, bool transitive = false)
    {
        // IDs are stored as typed (a CLI argument, a "blocked by" phrase), so every step of the walk matches without case,
        // like its first step: a case-sensitive join stopped at "BE-T1" vs "be-t1" and let AddLink close a cycle through it.
        if (!transitive) return [.. Rows("SELECT to_id FROM links WHERE from_id = $id COLLATE NOCASE AND kind = 'requires'", r => r.GetString(0), ("$id", id))];
        // Walked here over every requires link rather than by a recursive query: SQL Server's recursion has no UNION to stop
        // at a cycle (it fails at its depth limit), and a cycle is exactly what this is asked to find.
        var edges = Rows("SELECT from_id, to_id FROM links WHERE kind = 'requires'", r => (From: r.GetString(0), To: r.GetString(1)))
            .ToLookup(e => e.From, e => e.To, StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        // Without case, as the edges are looked up: "BE-T1" and "be-t1" are one ticket, listed once.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new Queue<string>(edges[id]);
        while (next.TryDequeue(out var x))
        {
            if (!seen.Add(x)) continue;
            found.Add(x);
            foreach (var y in edges[x]) next.Enqueue(y);
        }
        return found;
    }

    // ── Stories ─────────────────────────────────────────────────────────────

    public IReadOnlyList<StoredStory> Stories(string? repo = null) =>
        [.. Rows("SELECT uid, repo, story_id, status, glyph, suffix, text, source, parent_uid, epic, section, evidence, acceptance FROM stories " +
                 "WHERE $r IS NULL OR repo = $r COLLATE NOCASE ORDER BY repo COLLATE NOCASE, ordinal", ReadStory, ("$r", repo))];

    public IReadOnlyList<StoredStory> Story(string id) => StoryRows(id) is { Count: > 0 } found ? found : StoryRows(CurrentId(id));

    private List<StoredStory> StoryRows(string id) =>
        [.. Rows("SELECT uid, repo, story_id, status, glyph, suffix, text, source, parent_uid, epic, section, evidence, acceptance FROM stories " +
                 "WHERE story_id = $id COLLATE NOCASE ORDER BY repo, ordinal", ReadStory, ("$id", id))];

    private static StoredStory ReadStory(DbDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2),
        r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
        r.IsDBNull(8) ? null : r.GetInt64(8), r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
        r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12));

    /// <summary>
    /// Sets a story's status (done, partial or planned), swapping the glyph in its markdown too so the exported file
    /// matches. With several stories under one ID (it happens), pass <paramref name="repo"/>; all of them change otherwise.
    /// </summary>
    public int SetStoryStatus(string id, string status, string? repo = null)
    {
        var glyph = StoryDocument.GlyphOf(status);
        var stories = Story(id).Where(s => repo is null || s.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)).ToList();
        if (stories.Count == 0) throw new KeyNotFoundException($"No story {id}{(repo is null ? "" : " in " + repo)}.");
        using var tx = Begin();
        foreach (var s in stories)
        {
            Exec("UPDATE stories SET status = $s, glyph = $g WHERE uid = $u", tx, ("$s", status), ("$g", glyph), ("$u", s.Uid));
            if (s.Glyph is { } old)
            {
                var text = (string)Scalar("SELECT text FROM blocks WHERE repo = $r AND kind = 'story' AND ref = $u", tx, ("$r", s.Repo), ("$u", s.Uid.ToString(CultureInfo.InvariantCulture)))!;
                var first = text.Split('\n')[0];
                var swapped = s.Source == "table"
                    ? ReplaceCell(first, old, glyph)
                    : StoryDocument.StoryBullet().Replace(first, m => m.Value.Replace($"{m.Groups["id"].Value} {old}", $"{m.Groups["id"].Value} {glyph}", StringComparison.Ordinal), 1);
                Exec("UPDATE blocks SET text = $t WHERE repo = $r AND kind = 'story' AND ref = $u", tx,
                    ("$t", swapped + text[first.Length..]), ("$r", s.Repo), ("$u", s.Uid.ToString(CultureInfo.InvariantCulture)));
            }
        }
        tx.Commit();
        return stories.Count;
    }

    /// <summary>
    /// Adds a story under epic <paramref name="epic"/> with the next free <c>CODE-US-&lt;epic&gt;&lt;n&gt;</c> ID, written as a
    /// bullet after the epic's last story (or its heading). Returns the new ID.
    /// </summary>
    public string AddStory(string repo, string epic, string text, string status = "planned")
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A story needs text.", nameof(text));
        var glyph = StoryDocument.GlyphOf(status);
        var (name, code) = RepoRow(repo);
        var e = Rows("SELECT key FROM epics WHERE repo = $r AND key = $k COLLATE NOCASE", r => r.GetString(0), ("$r", name), ("$k", epic)).FirstOrDefault()
            ?? throw new KeyNotFoundException($"{name} has no epic {epic}; legacy epics can no longer be added (M.TIX-T404).");
        var prefix = $"{code}-US-{e}";

        // The next free ID is read inside the write transaction, as Add does for tickets: read before it, two agents adding
        // a story to the same epic at once both got the same ID.
        using var tx = Begin();
        var next = 1 + Rows("SELECT story_id FROM stories WHERE repo = $r AND story_id LIKE $p", tx, r => r.GetString(0), ("$r", name), ("$p", prefix + "%"))
            .Select(id => int.TryParse(id[prefix.Length..], out var n) ? n : 0).DefaultIfEmpty(0).Max();
        var id = prefix + next;
        var line = $"- **{id} {glyph}** {OneLine(text)}";
        // MAX over no rows is NULL (DBNull here), not a missing row.
        var after = Scalar(
            "SELECT MAX(b.ordinal) FROM blocks b WHERE b.repo = $r AND (" +
            "(b.kind = 'epic' AND b.ref = $e) OR (b.kind = 'story' AND b.ref IN (SELECT CAST(uid AS TEXT) FROM stories WHERE repo = $r AND epic = $e)))", tx,
            ("$r", name), ("$e", e)) as long? ?? throw new InvalidOperationException($"{name}'s epic {e} has no heading block.");
        var uid = (long)Scalar(
            "INSERT INTO stories (repo, story_id, epic, status, glyph, suffix, text, source, ordinal) " +
            "VALUES ($r, $id, $e, $s, $g, '', $t, 'bullet', (SELECT COALESCE(MAX(ordinal), -1) + 1 FROM stories WHERE repo = $r)) RETURNING uid", tx,
            ("$r", name), ("$id", id), ("$e", e), ("$s", status), ("$g", glyph), ("$t", OneLine(text)))!;
        InsertBlock(name, after + 1, "story", uid.ToString(CultureInfo.InvariantCulture), line, tx);
        Exec("INSERT OR IGNORE INTO links (from_id, to_id, kind, note) VALUES ($f, $t, 'part-of', 'story under its epic')", tx, ("$f", id), ("$t", $"{code}-EPIC-{e}"));
        tx.Commit();
        return id;
    }

    /// <summary>
    /// Rewrites a story's text (its bullet becomes one line; ID, glyph and suffix are kept). Its evidence and acceptance are
    /// read from the new text, as an import would read them.
    /// </summary>
    public void EditStory(string id, string text, string? repo = null)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A story needs text.", nameof(text));
        WriteStoryText(OneStory(id, repo), text);
    }

    /// <summary>Adds an <c>## Epic KEY — title</c> section just before the repo's ticket log.</summary>
    public void AddEpic(string repo, string key, string title)
    {
        var (name, _) = RepoRow(repo);
        if (Scalar("SELECT 1 FROM epics WHERE repo = $r AND key = $k COLLATE NOCASE", null, ("$r", name), ("$k", key)) is not null)
            throw new InvalidOperationException($"{name} already has epic {key}.");
        using var tx = Begin();
        var at = (long)(Scalar("SELECT COALESCE(MIN(ordinal), (SELECT COALESCE(MAX(ordinal), -1) + 1 FROM blocks WHERE repo = $r)) FROM blocks WHERE repo = $r AND kind = 'tickets'", tx, ("$r", name)) ?? 0L);
        Exec("INSERT INTO epics (repo, key, title, ordinal) VALUES ($r, $k, $t, (SELECT COALESCE(MAX(ordinal), -1) + 1 FROM epics WHERE repo = $r))", tx,
            ("$r", name), ("$k", key), ("$t", OneLine(title)));
        // A blank line before the heading, and one after it, so the view reads like the files did.
        InsertBlock(name, at, "epic", key, $"## Epic {key} — {OneLine(title)}", tx);
        InsertBlock(name, at, "raw", null, "", tx);
        InsertBlock(name, at + 2, "raw", null, "", tx);
        tx.Commit();
    }

    /// <summary>Appends a numbered item to the repo's priority backlog; story IDs in it are linked.</summary>
    public void AddBacklogItem(string repo, string text)
    {
        var (name, _) = RepoRow(repo);
        // Position and number are read inside the write transaction: read before it, two concurrent adds took the same
        // number and block position.
        using var tx = Begin();
        var last = Rows("SELECT b.ordinal, i.ordinal FROM blocks b JOIN backlog_items i ON i.repo = b.repo AND CAST(i.uid AS TEXT) = b.ref " +
                        "WHERE b.repo = $r AND b.kind = 'backlog' ORDER BY b.ordinal DESC LIMIT 1", tx, r => (r.GetInt64(0), r.GetInt64(1)), ("$r", name)).ToList();
        var heading = Rows("SELECT ordinal, text FROM blocks WHERE repo = $r AND kind = 'raw' AND text LIKE '%## Priority backlog%'", tx, r => (r.GetInt64(0), r.GetString(1)), ("$r", name)).FirstOrDefault();
        if (last.Count == 0 && heading.Item2 is null) throw new InvalidOperationException($"{name} has no '## Priority backlog' section.");
        var position = last.Count > 0 ? last[0].Item1 + 1 : heading.Item1 + 1;
        var number = Rows("SELECT COUNT(*) FROM backlog_items WHERE repo = $r", tx, r => r.GetInt64(0), ("$r", name)).Single() + 1;
        if (last.Count == 0)
        {
            // The heading's raw block can run on past the backlog (blank lines, later sections): split it where the backlog's
            // content ends, so the first item lands in the backlog rather than after whatever follows it.
            var lines = heading.Item2!.Split('\n');
            var at = Array.FindIndex(lines, l => l.Contains("## Priority backlog", StringComparison.Ordinal));
            var end = Array.FindIndex(lines, at + 1, l => l.StartsWith("# ", StringComparison.Ordinal) || l.StartsWith("## ", StringComparison.Ordinal));
            if (end < 0) end = lines.Length;
            while (end - 1 > at && lines[end - 1].Trim().Length == 0) end--;
            if (end < lines.Length)
            {
                Exec("UPDATE blocks SET text = $t WHERE repo = $r AND ordinal = $o", tx, ("$t", string.Join("\n", lines[..end])), ("$r", name), ("$o", heading.Item1));
                InsertBlock(name, heading.Item1 + 1, "raw", null, string.Join("\n", lines[end..]), tx);
            }
        }
        var item = (long)Scalar("INSERT INTO backlog_items (repo, ordinal, text) VALUES ($r, $o, $t) RETURNING uid", tx, ("$r", name), ("$o", position), ("$t", OneLine(text)))!;
        foreach (var sid in StoryDocument.StoryIdRef().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal))
            Exec("INSERT OR IGNORE INTO backlog_refs (item_uid, story_id) VALUES ($i, $s)", tx, ("$i", item), ("$s", sid));
        InsertBlock(name, position, "backlog", item.ToString(CultureInfo.InvariantCulture), $"{number}. {OneLine(text)}", tx);
        tx.Commit();
    }

    private (string Name, string Code) RepoRow(string repo) =>
        FindRepoRow(repo) ?? throw new KeyNotFoundException($"{repo} isn't in the ticket database.");

    /// <summary>The repo's current name and code, following its rename history from a former name; null if unknown.</summary>
    private (string Name, string Code)? FindRepoRow(string repo)
    {
        (string, string)? Lookup(string name) =>
            Rows("SELECT name, code FROM repos WHERE name = $r COLLATE NOCASE", r => (r.GetString(0), r.GetString(1)), ("$r", name))
                .Cast<(string, string)?>().FirstOrDefault();
        return Lookup(repo) ?? (ResolveRenamedName(repo) is { } current ? Lookup(current) : null);
    }

    /// <summary>Inserts a block at <paramref name="ordinal"/>, moving every later block of the repo down one.</summary>
    private void InsertBlock(string repo, long ordinal, string kind, string? reference, string text, DbTransaction tx)
    {
        // Two steps, so the (repo, ordinal) key never collides mid-update.
        Exec("UPDATE blocks SET ordinal = -ordinal - 1 WHERE repo = $r AND ordinal >= $o", tx, ("$r", repo), ("$o", ordinal));
        Exec("UPDATE blocks SET ordinal = -ordinal WHERE repo = $r AND ordinal < 0", tx, ("$r", repo));
        Exec("INSERT INTO blocks (repo, ordinal, kind, ref, text) VALUES ($r, $o, $k, $ref, $t)", tx, ("$r", repo), ("$o", ordinal), ("$k", kind), ("$ref", reference), ("$t", text));
    }

    private static string OneLine(string text) => string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();

    private static string ReplaceCell(string row, string old, string glyph)
    {
        var at = row.LastIndexOf(old, StringComparison.Ordinal);
        return at < 0 ? row : row[..at] + glyph + row[(at + old.Length)..];
    }

    // ── Checks and dump ─────────────────────────────────────────────────────

    /// <summary>Problems: bad ticket IDs/dates/types, codes that don't match, link endpoints that aren't a ticket, story or CODE-EPIC-KEY epic, and requires-cycles.</summary>
    public IReadOnlyList<string> Check()
    {
        var problems = new List<string>();
        foreach (var (name, code) in Repos())
            problems.AddRange(TicketRules.Validate(code, [.. Tickets(name).Select(t => t.Ticket)]).Select(p => $"{name}: {p}"));
        // Every endpoint must resolve to a ticket, a story or an epic by its CODE-EPIC-KEY id (the repo's current code).
        var ids = Rows("SELECT id FROM tickets UNION SELECT story_id FROM stories", r => r.GetString(0))
            .Concat(EpicIds().Select(e => e.Id)).Concat(Rows("SELECT id FROM milestones", r => r.GetString(0))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var l in AllLinks())
        {
            if (!ids.Contains(l.From)) problems.Add($"link {Escaped(l.From)} {l.Kind} {Escaped(l.To)}: no item {Shown(l.From)}");
            if (!ids.Contains(l.To)) problems.Add($"link {Escaped(l.From)} {l.Kind} {Escaped(l.To)}: no item {Shown(l.To)}");
        }
        foreach (var id in Rows("SELECT DISTINCT from_id FROM links WHERE kind = 'requires'", r => r.GetString(0)))
            if (Requires(id, transitive: true).Contains(id, StringComparer.OrdinalIgnoreCase)) problems.Add($"{id}: requires itself through a cycle");
        // A part-of cycle (M.TIX-T314): an item that is, through others, its own parent; reported per member, with the cycle.
        foreach (var cycle in Graph().Cycles(PartOf))
            foreach (var id in cycle.Distinct(StringComparer.OrdinalIgnoreCase))
                problems.Add($"{id}: is part of itself through a cycle ({string.Join(" → ", cycle)})");
        return problems;
    }

    // An endpoint with stray whitespace (a CR from a CRLF script, say) prints the same as a good ID; say so. One
    // that isn't a valid ID at all (another command's captured output, say, M.TIX-T264) is shown escaped and
    // capped, never dumped raw: it can be arbitrarily long and carry real newlines of its own.
    private static string Shown(string id) =>
        id.Trim() != id
            ? (id.Trim().Length == 0 ? "(blank; run 'tickets db check --fix')" : $"{Escaped(id.Trim())} (stray whitespace; run 'tickets db check --fix')")
            : LooksLikeAnId(id) ? id : $"{Truncated(id)} (not a valid ID; run 'tickets db check --fix')";

    /// <summary>
    /// Repairs links whose endpoint has stray whitespace or isn't a valid ID at all: a blank or garbled endpoint is
    /// removed, a padded one is trimmed (removed instead when the trimmed link already exists), each change going
    /// in the from-ticket's history; and a story's part-of link to its epic under an old repo code moves to the
    /// current CODE-EPIC-KEY. Every change is returned.
    /// </summary>
    public IReadOnlyList<string> RepairLinks()
    {
        var log = new List<string>();
        var tickets = Rows("SELECT id FROM tickets", r => r.GetString(0)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var broken = AllLinks().Where(l => l.From.Trim() != l.From || l.To.Trim() != l.To || !LooksLikeAnId(l.From.Trim()) || !LooksLikeAnId(l.To.Trim())).ToList();
        using var tx = Begin();
        foreach (var l in broken)
        {
            var (from, to) = (l.From.Trim(), l.To.Trim());
            Exec("DELETE FROM links WHERE from_id = $f AND to_id = $t AND kind = $k", tx, ("$f", l.From), ("$t", l.To), ("$k", l.Kind));
            string what;
            if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                what = "removed (blank endpoint)";
            else if (!LooksLikeAnId(from) || !LooksLikeAnId(to))
                what = "removed (not a valid ID)";
            else if (Exec("INSERT OR IGNORE INTO links (from_id, to_id, kind, note) VALUES ($f, $t, $k, $n)", tx, ("$f", from), ("$t", to), ("$k", l.Kind), ("$n", l.Note)) > 0)
                what = $"trimmed to {from} {l.Kind} {to}";
            else
                what = "removed (the trimmed link already exists)";
            var line = $"link {Truncated(l.From)} {l.Kind} {Truncated(l.To)}: {what}";
            log.Add(line);
            if (tickets.Contains(from))
                Exec("INSERT INTO ticket_events (ticket_id, at, field, old, new) VALUES ($id, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'), 'link', $o, $n)", tx,
                    ("$id", tickets.First(t => string.Equals(t, from, StringComparison.OrdinalIgnoreCase))), ("$o", $"{l.Kind} {Truncated(l.To)}"), ("$n", what.StartsWith("trimmed") ? $"{l.Kind} {to}" : null));
        }
        // A story's part-of link to its epic under a code its repo no longer has (Prose's SS-EPIC-G, its code now PRS):
        // retarget it to the repo's current CODE-EPIC-KEY when that epic exists.
        // Worked out here rather than in SQL, which joins text with || in SQLite and + in T-SQL: a part-of link from a story to
        // "<anything>-EPIC-<one of its repo's epic keys>" whose target is no epic now, retargeted to the repo's current code.
        var epics = EpicIds(tx);
        var current = epics.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var storyRepo = Rows("SELECT story_id, repo FROM stories", tx, r => (Id: r.GetString(0), Repo: r.GetString(1)))
            .ToLookup(s => s.Id, s => s.Repo, StringComparer.OrdinalIgnoreCase);
        var moves = Rows("SELECT from_id, to_id FROM links WHERE kind = 'part-of'", tx, r => (From: r.GetString(0), To: r.GetString(1)))
            .Where(l => !current.Contains(l.To))
            .SelectMany(l => storyRepo[l.From].SelectMany(repo => epics.Where(e => e.Repo == repo &&
                l.To.EndsWith("-EPIC-" + e.Key, StringComparison.OrdinalIgnoreCase) && l.To.Length > e.Key.Length + 6 &&
                !string.Equals(l.To, e.Id, StringComparison.OrdinalIgnoreCase))
                .Select(e => (l.From, l.To, e.Id))))
            .ToList();
        foreach (var (story, oldTo, newTo) in moves)
        {
            Exec("DELETE FROM links WHERE from_id = $f AND to_id = $t AND kind = 'part-of'", tx, ("$f", story), ("$t", oldTo));
            var added = Exec("INSERT OR IGNORE INTO links (from_id, to_id, kind, note) VALUES ($f, $t, 'part-of', 'story under its epic')", tx, ("$f", story), ("$t", newTo)) > 0;
            log.Add($"link {story} part-of {oldTo}: " + (added ? $"retargeted to {newTo} (the repo's current code)" : $"removed ({story} part-of {newTo} already exists)"));
        }
        tx.Commit();
        return log;
    }

    /// <summary>Every epic by its CODE-EPIC-KEY id (its repo's current code), with its repo and key.</summary>
    private List<(string Id, string Repo, string Key)> EpicIds(DbTransaction? tx = null) =>
        Rows("SELECT r.code, e.repo, e.key FROM epics e JOIN repos r ON r.name = e.repo", tx,
            r => ($"{r.GetString(0)}-EPIC-{r.GetString(2)}", r.GetString(1), r.GetString(2)));

    private static string Escaped(string id) => id.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    // Real IDs (tickets, stories CODE-US-n, epics CODE-EPIC-KEY) are short and drawn from a small character set. A
    // script that captures a command's merged stdout/stderr (PowerShell's $(...) under 2>&1, say) and passes the
    // whole blob as an ID fails this: it's long, and carries whitespace, control characters or punctuation no real
    // ID uses (M.TIX-T264).
    private static bool LooksLikeAnId(string id) => id.Length is > 0 and <= 80 && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_');

    // A safe, length-capped form of an endpoint for messages and history: escaped first (so a lone stray CR still
    // shows as \r, same as ever), then capped, since it may not be an ID at all and can be arbitrarily long.
    private static string Truncated(string s)
    {
        var escaped = Escaped(s);
        return escaped.Length <= 60 ? escaped : escaped[..60] + "…";
    }

    /// <summary>
    /// A readable, deterministic SQL dump of the whole database (one INSERT per row, in key order), committed
    /// beside it so changes show up as text diffs.
    /// </summary>
    /// <summary>The readable dump as one text: every part of <see cref="DumpParts"/>, in order.</summary>
    public string Dump() => string.Concat(DumpParts().Select(p => p.Text));

    /// <summary>
    /// The readable dump in files that each stay under <see cref="DumpPartMaxBytes"/> (M.TIX-T1041): one or more per table,
    /// named <c>NN-table-KK.sql</c> so an ordinal sort is the dump's order, and split only between rows. Concatenated, the
    /// parts are exactly <see cref="Dump"/>; a single file grew past GitHub's 100 MB limit and blocked every push.
    /// </summary>
    public IReadOnlyList<DumpPart> DumpParts()
    {
        var parts = new List<DumpPart>();
        var sb = new StringBuilder("-- MindAttic.Tickets database dump (the store of record is the SQL Server on mindattic-01).\n");
        var tables = new[]
        {
            ("meta", "key"), ("repos", "name"), ("epics", "repo, key"), ("stories", "uid"), ("backlog_items", "uid"), ("backlog_refs", "item_uid, story_id"),
            ("tickets", "repo, ordinal"), ("ticket_events", "seq"), ("ticket_queue", "ticket_id"), ("ticket_work", "ticket_id"), ("ticket_notes", "seq"), ("ticket_descriptions", "ticket_id"), ("ticket_names", "ticket_id"), ("ticket_labels", "ticket_id, label"), ("repo_renames", "seq"), ("id_history", "seq"), ("links", "from_id, to_id, kind"), ("blocks", "repo, ordinal"), ("saved_filters", "name"),
            ("milestones", "number"), ("milestone_repos", "milestone_id, repo"), ("milestone_checks", "milestone_id, number"), ("milestone_events", "seq"),
            ("milestone_pending", "milestone_id, item"), ("ticket_scope", "ticket_id"),
        };
        for (var t = 0; t < tables.Length; t++)
        {
            var (table, order) = tables[t];
            var part = 0;
            sb.Append("\n-- ").Append(table).Append('\n');
            long bytes = Encoding.UTF8.GetByteCount(sb.ToString());
            using (var cmd = Command($"SELECT * FROM {table} ORDER BY {order}", null, []))
            using (var r = cmd.ExecuteReader())
            {
                var cols = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToList();
                while (r.Read())
                {
                    var row = new StringBuilder("INSERT INTO ").Append(table).Append(" (").Append(string.Join(", ", cols)).Append(") VALUES (")
                        .Append(string.Join(", ", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL"
                            : r.GetValue(i) is long n ? n.ToString(CultureInfo.InvariantCulture)
                            : "'" + r.GetValue(i).ToString()!.Replace("'", "''", StringComparison.Ordinal) + "'")))
                        .Append(");\n").ToString();
                    var rowBytes = Encoding.UTF8.GetByteCount(row);
                    if (bytes + rowBytes > DumpPartMaxBytes && sb.Length > 0)
                    {
                        parts.Add(new DumpPart(DumpPartName(t, table, part++), sb.ToString()));
                        sb.Clear();
                        bytes = 0;
                    }
                    sb.Append(row);
                    bytes += rowBytes;
                }
            }
            parts.Add(new DumpPart(DumpPartName(t, table, part), sb.ToString()));
            sb.Clear();
        }
        return parts;
    }

    private static string DumpPartName(int table, string name, int part) =>
        string.Create(CultureInfo.InvariantCulture, $"{table:D2}-{name}-{part:D2}.sql");

    // ── Plumbing ────────────────────────────────────────────────────────────

    private int Exec(string sql, DbTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        if (server is not null && tx is null && ambient is null && WriteTarget().IsMatch(sql))
        {
            // A write on its own still queues on the write lock (M.TIX-T137): see Begin.
            using var own = Begin();
            var written = Exec(sql, own, args);
            own.Commit();
            return written;
        }
        using var cmd = Command(sql, tx, args);
        var n = cmd.ExecuteNonQuery();
        Wrote(sql, cmd.Transaction);
        return n;
    }

    /// <summary>The first column of the first row; an <c>int</c> (SQL Server's COUNT) comes back a <c>long</c>, as SQLite's does.</summary>
    private object? Scalar(string sql, DbTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        using var cmd = tx is null && CopyToRead(sql) is { } file ? FileCommand(file, sql, args) : Command(sql, tx, args);
        var v = cmd.ExecuteScalar();
        Wrote(sql, cmd.Transaction);
        return v switch { int i => (long)i, short s => (long)s, _ => v };
    }

    private List<T> Rows<T>(string sql, Func<DbDataReader, T> read, params (string Name, object? Value)[] args) =>
        Rows(sql, null, read, args);

    private List<T> Rows<T>(string sql, DbTransaction? tx, Func<DbDataReader, T> read, params (string Name, object? Value)[] args)
    {
        using var cmd = tx is null && CopyToRead(sql) is { } file ? FileCommand(file, sql, args) : Command(sql, tx, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(read(r));
        return list;
    }

    private DbCommand Command(string sql, DbTransaction? tx, (string Name, object? Value)[] args)
    {
        if (WriteTarget().IsMatch(sql)) RefuseWhileOffline();
        var cmd = db.CreateCommand();
        cmd.CommandText = server is null ? sql : ToTransactSql(sql);
        // A write transaction open on the connection takes every command: SQL Server refuses one without it.
        cmd.Transaction = tx ?? ambient;
        foreach (var (n, v) in args)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = server is null ? n : "@" + n.TrimStart('$', '@');
            p.Value = v ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    [GeneratedRegex(@"blocked by (?<id>(?:[A-Z]\.)?[A-Z][A-Z0-9]*-T\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BlockedBy();

    [GeneratedRegex(@"superseded by (?<id>(?:[A-Z]\.)?[A-Z][A-Z0-9]*-T\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SupersededBy();

    [GeneratedRegex(@"\b(?:[A-Z]\.)?[A-Z][A-Z0-9]*-T\d+\b")]
    private static partial Regex TicketId();
}
