using MindAttic.Log;
using MindAttic.Log.Extensions;
using MindAttic.Vault.Paths;
using Serilog;
using Serilog.Core;

namespace MindAttic.Tickets.Desktop;

/// <summary>
/// MindAttic.Log, the workspace's one logging schema: every Tickets process writes to the standalone
/// <c>MindAttic.Log.db</c> Vault assigns MindAttic.Tickets, tagged with its <c>Component</c> (Cli, Desktop, UiHost).
/// Browse it with MindAttic.Log.Reader.
/// </summary>
internal static class TicketsLog
{
    public const string Application = "MindAttic.Tickets";

    public static void Start(string component) =>
        Serilog.Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.WithProperty("Component", component)
            .WriteToMindAtticLog(new MindAtticLogOptions { Application = Application, DbPath = VaultPaths.LoggingDbPath(Application) })
            .CreateLogger();

    /// <summary>A logger whose entries land in the log's Category column as <paramref name="category"/>.</summary>
    public static ILogger For(string category) => Serilog.Log.ForContext(Constants.SourceContextPropertyName, category);

    public static void Stop() => Serilog.Log.CloseAndFlush();
}
