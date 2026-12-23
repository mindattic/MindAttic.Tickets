using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace MindAttic.Tickets.Data;

/// <summary>
/// The fenced close of the Orchestrator mesh (M.ORCH-T2584, MindAttic.Orchestrator docs/MESH_ARCHITECTURE.md f): with a mesh
/// config on this machine, read as the Orchestrator's Mesh/MeshConfig.cs reads it (<c>%APPDATA%\MindAttic\Mesh\database.json</c>,
/// <c>SqlServer</c> and <c>Machine</c>; <see cref="EnvVar"/> overrides the connection), and the ticket database on the same SQL
/// Server instance as the mesh database, <see cref="TicketsDb.CloseTree"/> reads the ticket's <c>mesh_claims</c> row in its own
/// write transaction, locked until the close commits, and refuses the close unless the claim is this caller's: no row or a
/// released one, or held by this machine and, when both are known, this CLI. A lease re-granted to another machine or CLI is a
/// new holder, so a stale one is fenced. No config, another instance, or no <c>mesh_claims</c> there: no check, as before.
/// The mesh database unreachable is the ticket database unreachable (one instance), so the close fails clearly with it.
/// </summary>
public sealed record MeshFence(string Server, string Database, string Machine)
{
    /// <summary>Overrides the file's connection string, as in the Orchestrator.</summary>
    public const string EnvVar = "MINDATTIC_MESH_SQLSERVER";

    /// <summary>The CLI the caller belongs to, as the Orchestrator's hooks name it (else the claude.exe it runs under).</summary>
    public const string CliEnvVar = "MINDATTIC_CLI_PID";

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MindAttic", "Mesh", "database.json");

    /// <summary>This machine's mesh fence, or null when it isn't in a mesh (or the config can't be read).</summary>
    public static MeshFence? Load(string? path = null)
    {
        var (connection, machine) = Read(path);
        if (string.IsNullOrWhiteSpace(connection)) return null;
        SqlConnectionStringBuilder b;
        try { b = new SqlConnectionStringBuilder(connection); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { return null; }
        return new(b.DataSource, string.IsNullOrWhiteSpace(b.InitialCatalog) ? "MindAttic.Mesh" : b.InitialCatalog,
            string.IsNullOrWhiteSpace(machine) ? Environment.MachineName.ToLowerInvariant() : machine.Trim());
    }

    /// <summary>The mesh database's full connection string as configured (credentials included: a password left out of the
    /// file comes from the sealed <c>sql-login.json</c> beside it, <see cref="MeshSqlLogin.Fill"/>), its database this fence's
    /// <see cref="Database"/>; null when it isn't configured or can't be read.</summary>
    public string? ConnectionString(string? path = null)
    {
        var (connection, _) = Read(path);
        if (string.IsNullOrWhiteSpace(connection)) return null;
        connection = MeshSqlLogin.Fill(connection, path is null ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "sql-login.json"))!;
        try { return new SqlConnectionStringBuilder(connection) { InitialCatalog = Database }.ConnectionString; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { return null; }
    }

    private static (string? Connection, string? Machine) Read(string? path)
    {
        string? connection = Environment.GetEnvironmentVariable(EnvVar);
        string? machine = null;
        try
        {
            var file = path ?? FilePath;
            if (File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (string.IsNullOrWhiteSpace(connection) && doc.RootElement.TryGetProperty("SqlServer", out var s) && s.ValueKind == JsonValueKind.String)
                    connection = s.GetString();
                if (doc.RootElement.TryGetProperty("Machine", out var m) && m.ValueKind == JsonValueKind.String)
                    machine = m.GetString();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return (connection, machine);
    }

    /// <summary>Whether the ticket database at <paramref name="ticketsConnection"/> is on the mesh database's instance, so one
    /// transaction can span both.</summary>
    public bool SameInstance(string ticketsConnection) =>
        SameInstance(Server, new SqlConnectionStringBuilder(ticketsConnection).DataSource, Resolve);

    /// <summary><see cref="SameInstance(string)"/>, and when it isn't, one warning a process on stderr that closes go unfenced.</summary>
    public bool Fences(string ticketsConnection)
    {
        var tickets = new SqlConnectionStringBuilder(ticketsConnection).DataSource;
        if (SameInstance(Server, tickets, Resolve)) return true;
        if (Interlocked.Exchange(ref warned, 1) == 0)
            Console.Error.WriteLine($"warning: the ticket database ({tickets}) and the mesh database ({Server}) are on different SQL Server " +
                                    "instances, so closes aren't fenced against mesh claims (M.ORCH-T2584)");
        return false;
    }

    private static int warned;

    /// <summary>Whether data sources <paramref name="a"/> and <paramref name="b"/> name one SQL Server instance: the same
    /// instance name and port, and the same host by text, as a tailnet short name and its <c>*.ts.net</c> name, or by sharing
    /// an address as <paramref name="resolve"/> gives them (null: unresolved, so the text decides).</summary>
    internal static bool SameInstance(string a, string b, Func<string, IReadOnlyCollection<IPAddress>?> resolve)
    {
        var (hostA, restA) = Split(a);
        var (hostB, restB) = Split(b);
        if (restA != restB) return false;
        if (hostA == hostB || TailnetShortName(hostA, hostB) || TailnetShortName(hostB, hostA)) return true;
        var ipsA = resolve(hostA);
        var ipsB = ipsA is { Count: > 0 } ? resolve(hostB) : null;
        return ipsB is { Count: > 0 } && ipsA!.Intersect(ipsB).Any();
    }

    private static bool TailnetShortName(string shortName, string fqdn) =>
        !shortName.Contains('.') && !IPAddress.TryParse(shortName, out _) && fqdn.EndsWith(".ts.net", StringComparison.Ordinal) &&
        fqdn.StartsWith(shortName + ".", StringComparison.Ordinal);

    /// <summary>The data source's instance, normalised: lower case, no <c>tcp:</c>/<c>np:</c> prefix, trailing dot or default
    /// port, this machine's own names as <c>localhost</c>; the instance name and any other port kept.</summary>
    internal static string Instance(string dataSource)
    {
        var (host, rest) = Split(dataSource);
        return host + rest;
    }

    private static (string Host, string Suffix) Split(string dataSource)
    {
        var s = dataSource.Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "tcp:", "np:" })
            if (s.StartsWith(prefix, StringComparison.Ordinal)) s = s[prefix.Length..];
        var port = "";
        var comma = s.LastIndexOf(',');
        if (comma >= 0) (s, port) = (s[..comma].TrimEnd(), s[(comma + 1)..].Trim());
        var slash = s.IndexOf('\\');
        var host = slash < 0 ? s : s[..slash];
        var instance = slash < 0 ? "" : s[slash..];
        var colon = host.LastIndexOf(':');
        if (port.Length == 0 && colon >= 0 && host.IndexOf(':') == colon && !host.StartsWith('['))
            (host, port) = (host[..colon], host[(colon + 1)..]);
        if (port == "1433") port = "";
        host = host.Trim('[', ']');
        // "." is this machine: test it before trimming a trailing dot, which would leave nothing (M.TIX-T808).
        if (host != ".") host = host.TrimEnd('.');
        if (host is "." or "(local)" or "127.0.0.1" or "::1" or "localhost" ||
            host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            host = "localhost";
        return (host, instance + (port.Length == 0 ? "" : "," + port));
    }

    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<string, IReadOnlyCollection<IPAddress>?> Resolved = new();

    /// <summary>The host's addresses (this machine's own for <c>localhost</c>), cached for the process; null when it doesn't
    /// resolve in <see cref="ResolveTimeout"/>.</summary>
    private static IReadOnlyCollection<IPAddress>? Resolve(string host) => Resolved.GetOrAdd(host, static h =>
    {
        if (IPAddress.TryParse(h, out var ip)) return [ip];
        try
        {
            var name = h == "localhost" ? Dns.GetHostName() : h;
            var lookup = Dns.GetHostAddressesAsync(name);
            if (!lookup.Wait(ResolveTimeout)) return null;
            var addresses = lookup.Result.ToHashSet();
            if (h == "localhost") addresses.UnionWith([IPAddress.Loopback, IPAddress.IPv6Loopback]);
            return addresses;
        }
        catch (Exception ex) when (ex is AggregateException or SocketException or ArgumentException) { return null; }
    });

    /// <summary>One batch: the claim rows (ticket, holder, cli, session) of the <paramref name="count"/> tickets passed as
    /// <c>@ticket0</c>..<c>@ticketN</c>, read with an update lock held to the end of the transaction, so no re-grant lands
    /// between the check and the close (M.TIX-T738: every ticket a close closes, in one round trip); no rows when the mesh
    /// database or its table isn't there.</summary>
    /// <param name="count">How many tickets.</param>
    /// <param name="hold">Whether the rows stay locked; false only to look (M.TIX-T1057).</param>
    internal string CheckSql(int count, bool hold = true)
    {
        var table = $"[{Database.Replace("]", "]]")}].dbo.mesh_claims".Replace("'", "''");
        var range = Enumerable.Range(0, count).ToList();
        return $"""
            IF OBJECT_ID(N'{table}') IS NOT NULL
                EXEC sp_executesql N'SELECT ticket, holder, cli, session FROM {table}{(hold ? " WITH (UPDLOCK, HOLDLOCK)" : "")} WHERE ticket IN ({string.Join(", ", range.Select(i => $"@t{i}"))});',
                    N'{string.Join(", ", range.Select(i => $"@t{i} NVARCHAR(64)"))}', {string.Join(", ", range.Select(i => $"@t{i} = @ticket{i}"))};
            """;
    }

    /// <summary>Why this caller may not close <paramref name="ticket"/> held as (<paramref name="holder"/>,
    /// <paramref name="cli"/>, <paramref name="session"/>), or null when it may. <paramref name="callerCli"/> is asked only when
    /// the claim is this machine's and names a CLI. A claim here whose CLI is gone (a crash, a kill) is orphaned and refuses
    /// nothing, as the Orchestrator's MeshClaims.CloseRefusal does (M.ORCH-T2904, M.TIX-T812): otherwise the tickets a dead CLI
    /// claimed could never be closed. <paramref name="isCliAlive"/> decides that, <see cref="IsCliAlive"/> by default.</summary>
    public string? Refusal(string ticket, string? holder, int? cli, string? session, Func<int?> callerCli, Func<int, bool>? isCliAlive = null)
    {
        if (holder is null) return null;
        var who = cli is { } c ? $" (CLI {c})" : "";
        if (!string.Equals(holder, Machine, StringComparison.OrdinalIgnoreCase))
            return $"{ticket} is claimed on {holder}{who} in the mesh; only the machine holding the claim closes it (M.ORCH-T2584).";
        if (cli is { } held && callerCli() is { } mine && mine != held && (isCliAlive ?? IsCliAlive)(held))
            return $"{ticket} is claimed by another CLI on this machine{who}" + (session is { Length: > 0 } ? $", session {session}" : "") +
                   "; only that CLI closes it (M.ORCH-T2584).";
        return null;
    }

    /// <summary>The calling CLI: <see cref="CliEnvVar"/>, else the claude.exe this process runs under; null outside one (the
    /// owner closing by hand).</summary>
    public static int? CallingCli()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(CliEnvVar), out var pid) && pid > 0) return pid;
        if (!OperatingSystem.IsWindows()) return null;
        var processes = Processes();
        pid = Environment.ProcessId;
        for (var i = 0; i < 8 && processes.TryGetValue(pid, out var p) && p.Parent != 0; i++)
        {
            pid = p.Parent;
            if (processes.TryGetValue(pid, out var up) && up.Exe.StartsWith("claude.exe", StringComparison.OrdinalIgnoreCase)) return pid;
        }
        return null;
    }

    /// <summary>The process names the CLIs go by, as the Orchestrator's ContextCycler.IsCliName lists them (Gemini's runs as node).</summary>
    private static readonly HashSet<string> CliNames =
        new(["claude", "codex", "kimi", "gemini", "node", "agy", "antigravity"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="pid"/> still runs as a CLI on this machine: running, and under a CLI's process name, so a
    /// pid a dead CLI left and a system process (svchost) reused counts as gone. Off Windows nothing can be told, so it's alive.</summary>
    public static bool IsCliAlive(int pid)
    {
        if (pid <= 0) return false;
        if (!OperatingSystem.IsWindows()) return true;
        return Processes().TryGetValue(pid, out var p) && CliNames.Contains(Path.GetFileNameWithoutExtension(p.Exe));
    }

    private static Dictionary<int, (int Parent, string Exe)> Processes()
    {
        var parents = new Dictionary<int, (int Parent, string Exe)>();
        var snap = CreateToolhelp32Snapshot(2 /* processes */, 0);
        if (snap == new IntPtr(-1)) return parents;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                parents[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, e.szExeFile ?? "");
        }
        finally { CloseHandle(snap); }
        return parents;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
