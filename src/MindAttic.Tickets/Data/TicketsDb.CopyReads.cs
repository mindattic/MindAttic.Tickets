using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MindAttic.Tickets.Data;

/// <summary>
/// Reads served from <c>data/Tickets.db</c> while it holds what the server does (M.TIX-T734). Across a long link each query
/// is a round trip (~110 ms to the shared server), and one command reads a dozen or more; brought up to the server by one
/// batched "what changed since" first (the copy every write already makes), the file answers them all locally. Only for a
/// process that asks (<see cref="ReadsFromCopy"/>, the CLI): the file is current at the moment it's brought up, and read
/// from for <see cref="CopyReadWindow"/> after, never inside a write, never after one until the write's own copy is made.
/// What only the server can answer (system-versioned history, change tracking, the catalog) is always asked of it.
/// <para>A schema check found current is also remembered on this machine for <see cref="SchemaCheckWindow"/>, so each
/// open doesn't ask it again.</para>
/// </summary>
public sealed partial class TicketsDb
{
    /// <summary>Whether this process reads from the file while it's current (the CLI turns it on; a long-lived app that
    /// pairs reads with the server's change versions leaves it off).</summary>
    public static bool ReadsFromCopy { get; set; }

    /// <summary>How long the file is read from after it was last found current, before the server is asked again.</summary>
    public static TimeSpan CopyReadWindow { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a schema check found current is trusted on this machine before an open asks it again.</summary>
    public static TimeSpan SchemaCheckWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The file, opened read-only for <see cref="CopyToRead"/>.</summary>
    private SqliteConnection? copy;

    /// <summary>When (<see cref="Environment.TickCount64"/>) the file stops being read from; 0 once a write starts.</summary>
    private long copyFreshUntil;

    /// <summary>Off for this instance: a comparison against the file, or the file couldn't be brought up.</summary>
    private bool copyReadsOff;

    /// <summary>The open trusted a recent schema check on this machine, which also found the store migrated.</summary>
    private bool schemaRemembered;

    [GeneratedRegex(@"FOR\s+SYSTEM_TIME|\bsys\.|CHANGE_TRACKING|CHANGETABLE|_versions\b|\bTOP\s*\(|OBJECT_ID|COL_LENGTH|@|\bN'", RegexOptions.IgnoreCase)]
    private static partial Regex ServerOnly();

    /// <summary>The file to read <paramref name="sql"/> from in the server's place, or null to ask the server.</summary>
    private SqliteConnection? CopyToRead(string sql)
    {
        if (server is null || !ReadsFromCopy || copyReadsOff || ambient is not null || touched.Count > 0
            || WriteTarget().IsMatch(sql) || ServerOnly().IsMatch(sql)) return null;
        if (Environment.TickCount64 >= copyFreshUntil)
        {
            if (!TicketsTrace.Time("bring the file up to read", FileIsCurrent))
            {
                copyReadsOff = true;
                return null;
            }
            copyFreshUntil = Environment.TickCount64 + (long)CopyReadWindow.TotalMilliseconds;
        }
        if (copy is null)
        {
            copy = new SqliteConnection($"Data Source={Path};Pooling=False;Mode=ReadOnly");
            copy.Open();
            Raw(copy, null, "PRAGMA busy_timeout = 15000;");
        }
        return copy;
    }

    private static SqliteCommand FileCommand(SqliteConnection file, string sql, (string Name, object? Value)[] args)
    {
        var cmd = file.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    // ── The schema check, remembered ────────────────────────────────────────

    private string SchemaMarkFile() => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(TicketsServer.ConfigFile)!,
        "schema-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(server!.Describe().ToUpperInvariant())))[..16] + ".txt");

    /// <summary>Whether changes are tracked, as a schema check on this machine found it recently for this build's schema;
    /// null when there's none to trust (never for a test's scratch database).</summary>
    private bool? RememberedSchema()
    {
        if (Environment.GetEnvironmentVariable(TicketsServer.TestEnvVar) is { Length: > 0 }) return null;
        try
        {
            var file = new FileInfo(SchemaMarkFile());
            if (!file.Exists || DateTime.UtcNow - file.LastWriteTimeUtc > SchemaCheckWindow) return null;
            var parts = File.ReadAllText(file.FullName).Split(' ');
            if (parts.Length < 2 || parts[0] != SchemaVersion.ToString(CultureInfo.InvariantCulture)) return null;
            return parts[1] == "tracked";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Remembers that the schema is current and the store migrated, after both were asked of the server.</summary>
    private void RememberSchema()
    {
        if (server is null || schemaRemembered || Environment.GetEnvironmentVariable(TicketsServer.TestEnvVar) is { Length: > 0 }) return;
        try
        {
            var path = SchemaMarkFile();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"{SchemaVersion} {(tracked ? "tracked" : "untracked")}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
