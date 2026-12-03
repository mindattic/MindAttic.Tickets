using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace MindAttic.Tickets.Data;

/// <summary>
/// While the shared SQL Server can't be reached (M.ORCH-T2596, MindAttic.Orchestrator docs/MESH_ARCHITECTURE.md f), a process
/// that reads from the copy (<see cref="ReadsFromCopy"/>, the CLI) serves reads from <c>data/Tickets.db</c>, opened read-only,
/// says so once on stderr, and refuses every write: nothing is filed, claimed or closed while the mesh's database is down.
/// The connect waits the Orchestrator's <c>meshConnectTimeoutSeconds</c> (<see cref="MeshDumpLease.ConnectTimeoutSeconds"/>),
/// and a server found unreachable isn't asked again for the rest of the process, so a hook calling the CLI costs seconds.
/// A server on this machine, and the SQLite file alone, are opened as before.
/// </summary>
public sealed partial class TicketsDb
{
    /// <summary>When the file being read in the unreachable server's place was last written (local time); null on the store itself.</summary>
    public DateTime? OfflineCopyFrom { get; }

    /// <summary>The connect timeout for a shared server, instead of the Orchestrator's setting (a test's bogus server).</summary>
    internal static int? SharedConnectTimeoutSeconds { get; set; }

    /// <summary>The shared servers this process found unreachable.</summary>
    private static readonly ConcurrentDictionary<string, byte> Unreachable = new(StringComparer.Ordinal);

    private static int warnedOffline;

    /// <summary>The server's connection, or null when it's a shared server this process can't reach and the file can be read instead.</summary>
    private DbConnection? OpenServer(TicketsServer server)
    {
        if (!ReadsFromCopy || server.IsLocal() || !File.Exists(Path)) return server.Open();
        if (!Unreachable.ContainsKey(server.ConnectionString))
        {
            try { return server.Open(SharedConnectTimeoutSeconds ?? MeshDumpLease.ConnectTimeoutSeconds()); }
            catch (SqlException e) when (TicketsServer.IsUnreachable(e)) { Unreachable.TryAdd(server.ConnectionString, 0); }
        }
        return null;
    }

    private string CopyTime() =>
        OfflineCopyFrom!.Value.ToString(OfflineCopyFrom.Value.Date == DateTime.Today ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private void WarnOffline()
    {
        if (Interlocked.Exchange(ref warnedOffline, 1) == 0)
            Console.Error.WriteLine($"shared ticket database unreachable - showing the local copy from {CopyTime()}; it may be stale");
    }

    /// <summary>Refuses a write while the file is read in the unreachable server's place.</summary>
    private void RefuseWhileOffline()
    {
        if (OfflineCopyFrom is not null)
            throw new InvalidOperationException(
                $"shared ticket database unreachable - nothing is filed, claimed or closed until it is back (the local copy from {CopyTime()} is read-only).");
    }
}
