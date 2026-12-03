using System.ComponentModel;
using MindAttic.Tickets.Data;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary><c>tickets db server</c> (M.TIX-T131): where the ticket database is kept, and moving it between
/// data/Tickets.db (SQLite) and its SQL Server database.</summary>
public sealed class DbServerStatusCommand : Command<WorkspaceSettings>
{
    public override int Execute(CommandContext context, WorkspaceSettings settings)
    {
        using var db = Db.Open(settings);
        AnsiConsole.MarkupLine(db.OnServer
            ? $"[bold]SQL Server[/]: the ticket database is in {Output.Esc(db.Store)}; {Output.Esc(db.Path)} is its copy, rewritten after every change (the hooks and git read it)."
            : $"[bold]SQLite[/]: the ticket database is {Output.Esc(db.Path)}. Run [blue]tickets db server migrate[/] to move it to SQL Server.");
        if (db.LastCopyError is { } error) AnsiConsole.MarkupLine($"[yellow]The last copy into the file failed: {Output.Esc(error)}[/]");
        // Said only when it's so (M.TIX-T344): the copy is then every written table read whole, which is slow over the internet.
        if (db.ChangeTrackingProblem() is { } untracked) AnsiConsole.MarkupLine($"[yellow]The copy is rewritten table by table, not by the rows that changed: {Output.Esc(untracked)}[/]");
        if (db.OnServer)
            AnsiConsole.MarkupLine(db.IsVersioned()
                ? "Tickets, their approval and priority, and links are [bold]system-versioned[/]: every save is kept ([blue]tickets ticket show <ID> --versions[/])."
                : $"[yellow]Not versioned yet[/]{(TicketsDb.VersioningError is { } why ? ": " + Output.Esc(why) : ".")}");
        if (TicketsDb.VersioningBackup is { } backup) AnsiConsole.MarkupLine($"Versioned just now; the database was backed up first to {Output.Esc(backup)}.");
        var table = new Table().Border(TableBorder.Rounded).AddColumn("Table").AddColumn(db.OnServer ? "SQL Server" : "Store", c => c.RightAligned()).AddColumn("Tickets.db", c => c.RightAligned());
        foreach (var (name, store, file) in db.Counts())
            table.AddRow(name, store.ToString(System.Globalization.CultureInfo.InvariantCulture), file.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AnsiConsole.Write(table);
        return 0;
    }
}

public sealed class DbServerMigrateCommand : Command<DbServerMigrateCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--server <NAME>")]
        [Description("The SQL Server instance (default: localhost, the full instance beside the Prose database).")]
        [DefaultValue("localhost")]
        public string Server { get; init; } = "localhost";

        [CommandOption("--database <NAME>")]
        [Description("The database to keep it in (created when it isn't there).")]
        [DefaultValue(TicketsServer.DefaultDatabase)]
        public string Database { get; init; } = TicketsServer.DefaultDatabase;

        [CommandOption("--connection <STRING>")]
        [Description("A full connection string, instead of --server and --database.")]
        public string? Connection { get; init; }

        [CommandOption("--replace")]
        [Description("Copy over a SQL Server database that already holds tickets.")]
        public bool Replace { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var file = TicketsDb.DefaultPath(settings.Workspace.Root);
        var connection = settings.Connection ?? TicketsServer.DefaultConnection(settings.Server, settings.Database);
        foreach (var c in TicketsDb.MigrateToServer(file, connection, settings.Replace))
            AnsiConsole.MarkupLine($"  {c.Table,-14} {c.Rows,7} rows");
        AnsiConsole.MarkupLine($"[green]The ticket database is in {Output.Esc(new TicketsServer(connection).Describe())} now[/]; every tickets command, " +
            $"Tickets Desktop and the orchestrator use it at their next open. {Output.Esc(file)} stays its copy. [blue]tickets db server back[/] returns it to SQLite.");
        return 0;
    }
}

public sealed class DbServerBackCommand : Command<WorkspaceSettings>
{
    public override int Execute(CommandContext context, WorkspaceSettings settings)
    {
        var file = TicketsDb.DefaultPath(settings.Workspace.Root);
        if (TicketsServer.Configured() is not { } connection)
        {
            AnsiConsole.MarkupLine($"The ticket database is {Output.Esc(file)} already.");
            return 0;
        }
        foreach (var c in TicketsDb.MigrateToSqlite(file, connection)) AnsiConsole.MarkupLine($"  {c.Table,-14} {c.Rows,7} rows");
        AnsiConsole.MarkupLine($"[green]{Output.Esc(file)} is the ticket database again[/]; the SQL Server database is left as it was.");
        return 0;
    }
}

/// <summary>
/// <c>tickets db schema --print|--check</c> (hidden, M.TIX-T739): MindAttic.Orchestrator's setup-node.ps1 owner step, as
/// <c>orchestrator mesh schema</c> is the mesh database's. <c>--print</c> writes the whole idempotent SQL Server schema
/// (<see cref="TicketsDb.SchemaScript"/>), which setup-node runs on the shared server as its administrator. <c>--check</c> asks
/// the configured server with this machine's own login: exit 0 when the schema is current and the login is not
/// <c>db_owner</c>, 2 (with the reason) when the owner step is due, 3 when the database can't be reached, 1 when this machine
/// keeps its tickets in SQLite.
/// </summary>
public sealed class DbSchemaCommand : Command<DbSchemaCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--print")]
        public bool Print { get; init; }

        [CommandOption("--check")]
        public bool Check { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        if (settings.Print)
        {
            Console.Out.Write(TicketsDb.SchemaScript());
            return 0;
        }
        if (!settings.Check) { Console.Error.WriteLine("Give --print (the schema's T-SQL) or --check (whether the owner step is due)."); return 1; }
        if (TicketsServer.Configured() is not { } connection) { Console.Error.WriteLine("This machine keeps its tickets in SQLite, not SQL Server."); return 1; }
        TicketsDb.SchemaState state;
        try { state = TicketsDb.ReadSchemaState(new TicketsServer(connection), MeshDumpLease.ConnectTimeoutSeconds()); }
        catch (Microsoft.Data.SqlClient.SqlException ex) { Console.Error.WriteLine("The ticket database didn't answer: " + ex.Message); return 3; }
        if (TicketsDb.OwnerStepDue(state) is { } why) { Console.WriteLine(why); return 2; }
        Console.WriteLine($"Schema version {state.Version}, this login holds data rights only.");
        return 0;
    }
}
