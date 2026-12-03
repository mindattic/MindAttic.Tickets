using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using MindAttic.Tickets.Data;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// Writes a read-only snapshot of the database as a local site (index.html + data.js) and opens it in
/// MindAttic.Browser, which serves the folder at https://tickets.local/. See docs/VIEWER.md.
/// </summary>
public sealed class ViewCommand : Command<ViewCommand.Settings>
{
    public const string Host = "tickets.local";
    public static readonly string BrowserExe = SetupConfig.Current.ReleaseExe("MindAttic.Browser", "MindAttic.Browser.exe");

    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--repo <NAME>")]
        [Description("Open with this repo selected (the export always holds every repo).")]
        public string? Repo { get; init; }

        [CommandOption("--out <DIR>")]
        [Description(@"Where to write the site. Default: %LOCALAPPDATA%\MindAttic\Tickets\viewer.")]
        public string? Out { get; init; }

        [CommandOption("--no-open")]
        [Description("Write the files and print the folder; don't open anything.")]
        public bool NoOpen { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        if (settings.Repo is { } repo && !db.Repos().Any(r => r.Name.Equals(repo, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"No repo named '{repo}' in the ticket database.");

        var dir = settings.Out ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Tickets", "viewer");
        Write(db, dir, settings.Repo);
        if (settings.NoOpen) { Console.WriteLine(dir); return 0; }

        if (File.Exists(BrowserExe))
            Process.Start(new ProcessStartInfo(BrowserExe) { ArgumentList = { dir, "--host", Host }, UseShellExecute = false });
        else
        {
            AnsiConsole.MarkupLine($"[grey]MindAttic.Browser isn't installed ({Output.Esc(BrowserExe)}); opening with the default browser.[/]");
            Process.Start(new ProcessStartInfo(Path.Combine(dir, "index.html")) { UseShellExecute = true });
        }
        AnsiConsole.MarkupLine($"Opened {Output.Esc(dir)}");
        return 0;
    }

    /// <summary>Writes index.html and data.js into <paramref name="dir"/>. Rewrites both every time.</summary>
    public static void Write(TicketsDb db, string dir, string? selectedRepo = null)
    {
        Directory.CreateDirectory(dir);
        using (var page = typeof(ViewCommand).Assembly.GetManifestResourceStream("viewer/index.html")
            ?? throw new InvalidOperationException("viewer/index.html isn't embedded in the tickets CLI."))
        using (var file = File.Create(Path.Combine(dir, "index.html")))
            page.CopyTo(file);

        var names = db.Names();
        var weights = db.GraphWeights();
        var data = new
        {
            generated = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            selectedRepo,
            repos = db.Repos().Select(r => new { name = r.Name, code = r.Code }),
            tickets = db.Tickets().Select(t => new
            {
                repo = t.Repo, id = t.Ticket.Id, name = names.GetValueOrDefault(t.Ticket.Id), date = t.Ticket.Date, type = t.Ticket.Type,
                status = t.Ticket.Status, summary = t.Ticket.Summary, @ref = t.Ticket.Ref,
                weight = weights.GetValueOrDefault(t.Ticket.Id)?.Value ?? 0, why = weights.GetValueOrDefault(t.Ticket.Id)?.Why ?? "",
            }),
            // The node graph (M.TIX-T315): every link, drawn by the page's Graph tab.
            links = db.AllLinks().Select(l => new { from = l.From, to = l.To, kind = l.Kind }),
            colours = db.Repos().ToDictionary(r => r.Name, r => GraphLayout.RepoColour(r.Name)),
            stories = db.Stories().Select(s => new
            {
                repo = s.Repo, id = s.Id, status = s.Status, glyph = s.Glyph, epic = s.Epic ?? s.Section,
                text = s.Text, evidence = s.Evidence,
            }),
        };
        // The default encoder escapes < > & ' so no ticket text can close the script or inject markup.
        File.WriteAllText(Path.Combine(dir, "data.js"), "window.TICKETS = " + JsonSerializer.Serialize(data) + ";\n");
    }
}
