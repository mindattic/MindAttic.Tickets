using System.ComponentModel;
using System.Text;
using System.Text.Json;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

internal static class Db
{
    public static TicketsDb Open(WorkspaceSettings s) =>
        TicketsDb.OpenIfMigrated(s.Workspace.Root) ?? throw new InvalidOperationException("The workspace isn't migrated to the ticket database yet; run 'tickets db migrate'.");

    /// <summary>Re-renders the generated USER_STORIES.md views a change touched (only files that differ are written).</summary>
    public static void Rerender(TicketsDb db, WorkspaceSettings s) => db.Render(s.Workspace);

    /// <summary>Ticket → tickets it waits for, from the orchestrator's 'block X --by Y' settings, if it has any.</summary>
    public static Dictionary<string, IReadOnlyList<string>> OrchestratorBlocks()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MindAttic", "MindAttic.Orchestrator", "settings.json");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("BlockedBy", out var b) || b.ValueKind != JsonValueKind.Object) return [];
            return b.EnumerateObject().ToDictionary(p => p.Name, p => (IReadOnlyList<string>)[.. p.Value.EnumerateArray().Select(x => x.GetString()!)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
}

public sealed class DbMigrateCommand : Command<DbMigrateCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--cutover")]
        [Description("After every file is verified to rebuild byte-for-byte, turn each repo's USER_STORIES.md into a generated view of the database.")]
        public bool Cutover { get; init; }

        [CommandOption("--db <PATH>")]
        [Description("Database file. Default: <root>/MindAttic.Tickets/data/Tickets.db")]
        public string? DbPath { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var ws = settings.Workspace;
        var path = settings.DbPath ?? TicketsDb.DefaultPath(ws.Root);
        using var db = TicketsDb.Open(path);
        var report = db.Import(ws.Repos(), Db.OrchestratorBlocks());

        var table = new Table().Border(TableBorder.Rounded).AddColumns("Repo", "Code", "Epics", "Stories", "Backlog", "Tickets", "Links", "Rebuilds exactly");
        foreach (var r in report)
            table.AddRow(Output.Esc(r.Repo), r.Code, $"{r.Epics}", $"{r.Stories}", $"{r.BacklogItems}", $"{r.Tickets}", $"{r.Links}", r.RoundTrips ? "[green]yes[/]" : "[red]NO[/]");
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"{report.Count} repos · {report.Sum(r => r.Epics)} epics · {report.Sum(r => r.Stories)} stories · {report.Sum(r => r.BacklogItems)} backlog items · " +
            $"{report.Sum(r => r.Tickets)} tickets · {db.AllLinks().Count} links → {Output.Esc(db.Path)}");

        var bad = report.Where(r => !r.RoundTrips).ToList();
        if (bad.Count > 0)
        {
            AnsiConsole.MarkupLine($"[red]{bad.Count} file(s) don't rebuild exactly; nothing was cut over.[/]");
            return 1;
        }
        if (!settings.Cutover)
        {
            AnsiConsole.MarkupLine("[grey]Every file rebuilds byte-for-byte. Nothing in the repos was changed; --cutover turns their USER_STORIES.md into generated views.[/]");
            return 0;
        }

        var written = db.Render(ws, report.Select(r => r.Repo));
        AnsiConsole.MarkupLine($"[green]Cut over {report.Count} repos:[/] each USER_STORIES.md is now a generated view of the database ({written.Count} rewritten). Commit them, then 'tickets db sync'.");
        return 0;
    }
}

public sealed class DbExportCommand : Command<DbExportCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandOption("--out <FILE>")]
        [Description("Write here instead of printing.")]
        public string? Out { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var repo = settings.ResolveRepo();
        var bytes = db.Export(repo.Name) ?? throw new InvalidOperationException($"{repo.Name} isn't in the ticket database.");
        if (settings.Out is { } o) File.WriteAllBytes(o, bytes);
        else Console.Out.Write(Encoding.UTF8.GetString(bytes).TrimStart('﻿'));
        return 0;
    }
}

public sealed class DbCheckCommand : Command<DbCheckCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--fix")]
        [Description("First repair links with a broken endpoint (stray whitespace: trim it, or remove a blank, duplicate or otherwise-invalid one); each change is printed and logged in the ticket's history.")]
        public bool Fix { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        if (settings.Fix)
            foreach (var line in db.RepairLinks()) AnsiConsole.MarkupLine($"[cyan]fixed[/] {Output.Esc(line)}");
        var problems = db.Check().Concat(db.StaleViews(settings.Workspace).Select(r => $"{r}: docs/USER_STORIES.md isn't its current view (hand-edited or not rendered); run 'tickets db render'")).ToList();
        foreach (var p in problems) AnsiConsole.MarkupLine($"[yellow]{Output.Esc(p)}[/]");
        AnsiConsole.MarkupLine(problems.Count == 0 ? "[green]No problems.[/]" : $"[grey]{problems.Count} problem(s)[/]");
        return problems.Count == 0 ? 0 : 1;
    }
}

public sealed class DbRenderCommand : Command<DbRenderCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--repo <NAME>")]
        public string? Repo { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var written = db.Render(settings.Workspace, settings.Repo is null ? null : [settings.Repo]);
        AnsiConsole.MarkupLine(written.Count == 0 ? "[grey]Every view is current.[/]" : $"[green]Rewrote[/] {Output.Esc(string.Join(", ", written))}");
        return 0;
    }
}

public sealed class DbSyncCommand : Command<DbSyncCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--no-push")]
        public bool NoPush { get; init; }

        [CommandOption("--ticket <ID>")]
        [Description("The ticket this sync commits for. Default: the tickets whose rows or history changed since the committed dump.")]
        public string? Ticket { get; init; }
    }

    /// <summary>
    /// Writes the readable dump and commits both files in the MindAttic.Tickets repo when anything changed.
    /// Every other repo's agents share this one database file, so it's never staged speculatively: whether
    /// there's anything to commit is decided from the dump text alone, before <c>git add</c> touches the
    /// index, and anything that stops the commit from landing (the hook rejects it, git errors, an
    /// exception) always resets the index back to clean. Otherwise a failed or partial sync would leave
    /// data/Tickets.db and data/Tickets.sql staged — including whatever other tickets changed them since
    /// the last sync — for the next, unrelated commit in this repo to sweep in.
    /// </summary>
    public override int Execute(CommandContext context, Settings settings)
    {
        var self = settings.Workspace.Find(TicketsDb.HomeFolder(settings.Workspace.Root)) ?? throw new InvalidOperationException("No MindAttic.Tickets repo in the workspace.");
        string dump;
        using (var db = Db.Open(settings))
        {
            // Changes made outside the CLI (the orchestrator's GitHub intake) reach the views here; each repo commits its own.
            if (db.Render(settings.Workspace) is { Count: > 0 } views)
                AnsiConsole.MarkupLine($"[grey]Refreshed the USER_STORIES.md view in {Output.Esc(string.Join(", ", views))}.[/]");
            // On SQL Server (M.TIX-T131) the file committed is the copy: rewritten whole first, so a copy a write couldn't
            // make then is made now, and the commit holds what the server does.
            db.CopyAll();
            dump = db.Dump();
            if (settings.Ticket is { } t && db.Ticket(t) is null) throw new InvalidOperationException($"No ticket {t} in the ticket database.");
        }

        // Decide whether this sync has anything to commit before the database or its dump ever touch the
        // index: comparing the two dump texts needs no git state at all.
        var committed = Git.Run(self.Path, "show", "HEAD:" + TicketsDb.DumpRelativePath);
        var before = committed.Ok ? committed.Output : null;
        if (before == dump)
        {
            AnsiConsole.MarkupLine("[grey]No changes to the ticket database since the last sync.[/]");
            return 0;
        }

        // In a mesh only the dump_commit lease holder commits these files (M.ORCH-T2587); a peer regenerates them and stops.
        var lease = MeshDumpLease.For(MeshFence.Load());
        long? generation = null;
        if (lease is not null)
        {
            generation = lease.Take(out var refused);
            if (generation is null)
            {
                File.WriteAllText(Path.Combine(self.Path, TicketsDb.DumpRelativePath.Replace('/', Path.DirectorySeparatorChar)), dump, new UTF8Encoding(false));
                AnsiConsole.MarkupLine($"[grey]Regenerated the ticket database here, not staged: {Output.Esc(refused ?? "")}.[/]");
                return 0;
            }
        }
        try { return Commit(settings, self, before, dump); }
        finally { if (lease is not null && generation is { } g) lease.Release(g); }
    }

    private static int Commit(Settings settings, Repo self, string? before, string dump)
    {
        var files = new List<string> { TicketsDb.RelativePath, TicketsDb.DumpRelativePath };
        var subject = SyncCommit.Subject(SyncCommit.ChangedTickets(before, dump), settings.Ticket);
        try
        {
            if (subject is null)
            {
                // Nothing names this sync (no --ticket, and no ticket row or history changed, e.g. a story/epic/backlog
                // edit alone): open a closed chore ticket here to carry it instead of leaving the database staged
                // indefinitely for some later ticketed sync.
                Ticket ticket;
                using (var db = Db.Open(settings))
                {
                    ticket = db.Add(self.Name, "chore", TicketRules.Closed, "Sync the ticket database for changes that touched no ticket (story, epic or backlog edits)", "");
                    if (db.Render(settings.Workspace, [self.Name]).Count > 0) files.Add(StoryFile.RelativePath);
                    dump = db.Dump();
                }
                subject = SyncCommit.Subject([], ticket.Id)!; // ticket.Id is given explicitly, so Subject never returns null here
            }
            File.WriteAllText(Path.Combine(self.Path, TicketsDb.DumpRelativePath.Replace('/', Path.DirectorySeparatorChar)), dump, new UTF8Encoding(false));
            // A failed add (another git holding index.lock) stages nothing, and the diff below would then read as
            // "no changes" and exit 0 with the database left uncommitted.
            var add = Git.Run(self.Path, ["add", "--", .. files]);
            if (!add.Ok) throw new InvalidOperationException("git add failed: " + (add.Output + add.Error).Trim());
            if (Git.Run(self.Path, ["diff", "--cached", "--quiet", "--", .. files]).Ok)
            {
                AnsiConsole.MarkupLine("[grey]No changes to the ticket database since the last sync.[/]");
                return 0;
            }
            var commit = Git.Run(self.Path, ["commit", "-q", "-m", subject, "--", .. files]);
            if (!commit.Ok) throw new InvalidOperationException("git commit failed: " + (commit.Output + commit.Error).Trim());
        }
        catch
        {
            // Never leave these files staged for whatever commit happens next in this repo: only a sync
            // that actually commits may touch the index for them.
            Git.Run(self.Path, ["reset", "-q", "--", .. files]);
            throw;
        }
        AnsiConsole.MarkupLine($"[green]Committed the ticket database:[/] {Output.Esc(subject)}");
        if (settings.NoPush) return 0;
        var push = Git.Run(self.Path, "push", "-q");
        AnsiConsole.MarkupLine(push.Ok ? "[green]Pushed.[/]" : $"[yellow]Push failed (pull and sync again):[/] {Output.Esc((push.Output + push.Error).Trim())}");
        return push.Ok ? 0 : 1;
    }
}

public sealed class TicketShowCommand : Command<TicketShowCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";

        [CommandOption("--json")]
        public bool Json { get; init; }

        [CommandOption("--diff")]
        [Description("Also show the full diff of each commit that mentions it.")]
        public bool Diff { get; init; }

        [CommandOption("--versions")]
        [Description("Every version of the ticket, oldest first: number, when, and what each save changed.")]
        public bool Versions { get; init; }

        [CommandOption("--version <N>")]
        [Description("The ticket as version N read (1 is as filed; the highest is now), its changes from the version before marked.")]
        public int? Version { get; init; }

        public override ValidationResult Validate() =>
            Version is < 1 ? ValidationResult.Error("--version counts from 1")
            : Versions && Version is not null ? ValidationResult.Error("--versions and --version: pick one")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var (repo, t) = db.Ticket(settings.Id) ?? throw new KeyNotFoundException($"No ticket {settings.Id}.");
        if (settings.Versions || settings.Version is not null) return ShowVersions(db, t, settings);
        var links = db.Links(t.Id);
        var history = db.History(t.Id);
        var notes = db.Notes(t.Id);
        // The end-to-end view (M.TIX-T134, taken over from orchestrator show): the row, its queue and work state, links,
        // history and the commits that mention it.
        var (approval, priority) = db.QueueState(t.Id);
        var work = db.Work(t.Id);
        var labels = db.Labels(t.Id);
        // Its commits (M.TIX-T85): those whose subject names it, in its repo, each linked to GitHub; --diff adds their patches.
        var repoPath = settings.Workspace.Find(repo)?.Path;
        var commits = repoPath is null ? [] : TicketCommits.Find(t.Id, repoPath);
        var diff = settings.Diff && repoPath is not null ? TicketCommits.Log(t.Id, repoPath, diff: true) : null;
        var description = db.Description(t.Id);
        var name = db.Name(t.Id);
        // Its neighbours in the node graph (M.TIX-T314), each read from its side: parents, children, prerequisites, required-by, related.
        var relations = db.Graph().Relations(t.Id);
        object Rel(string role) => relations.Where(r => r.Role == role).Select(r => new { id = r.Node.Id, name = r.Node.Name, status = r.Node.Status, repo = r.Node.Repo, caption = r.Node.Caption });
        // The milestones it's on (M.TIX-T335): linked to one itself, or through what it's part of.
        var milestones = db.MilestonesOf(t.Id);
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                repo, id = t.Id, name, caption = TicketsDb.Caption(t.Id, name, t.Summary), date = t.Date, type = t.Type, status = t.Status, summary = t.Summary, @ref = t.Ref,
                description,
                formerIds = db.IdHistory(t.Id).Select(c => c.OldId),
                requires = db.Requires(t.Id), links = links.Select(l => new { from = l.From, kind = l.Kind, to = l.To, note = l.Note }),
                parents = Rel("parent"), children = Rel("child"), prerequisites = Rel("requires"), requiredBy = Rel("required-by"), related = Rel("related"),
                otherLinks = relations.Where(r => r.Role is not ("parent" or "child" or "requires" or "required-by" or "related"))
                    .Select(r => new { role = r.Role, id = r.Node.Id, name = r.Node.Name, status = r.Node.Status }),
                history = history.Select(e => new { at = e.At, field = e.Field, old = e.Old, @new = e.New }),
                notes = notes.Select(n => new { seq = n.Seq, author = n.Author, at = n.At, markdown = n.Markdown }),
                milestones = milestones.Select(x => new { id = x.Milestone.Id, name = x.Milestone.Name, state = x.Milestone.State, direct = x.Direct }),
                approval,priority, assignee = work.Assignee, reserved = work.Reserved, labels,
                working = work.IsWorking ? new { login = work.Login, session = work.Session, since = work.Since, stale = work.IsStale(DateTime.UtcNow) } : null,
                commits = commits.Select(c => new { hash = c.Hash, shortHash = c.ShortHash, date = c.Date, author = c.Author, subject = c.Subject, url = c.Url }),
                diff,
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        AnsiConsole.MarkupLine($"[bold]{Output.Esc(t.Id)}[/]" + (name is not null ? $" · [bold]{Output.Esc(name)}[/]" : "") +
            $" · {Output.Esc(repo)} · {Output.Esc(t.Type)} · {Output.Esc(t.Status)} · opened {Output.Esc(t.Date)}");
        AnsiConsole.WriteLine(t.Summary);
        AnsiConsole.MarkupLine($"[grey]Ref:[/] {Output.Esc(t.Ref)}");
        AnsiConsole.MarkupLine($"[grey]Queue:[/] {Output.Esc(approval)}, priority {priority.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
            (work.Assignee is { } who ? $" · [grey]assigned to[/] {Output.Esc(who)}" : "") +
            (work.Reserved > 0 ? $" · {Output.Esc(TokenText.Format(work.Reserved))} [grey]reserved[/]" : ""));
        if (TicketsDb.LevelOf(labels) is { } level) AnsiConsole.MarkupLine($"[grey]Level:[/] {Output.Esc(level)}");
        if (MindAttic.Tickets.Buildup.DescriptionSections.Read(description, MindAttic.Tickets.Buildup.DescriptionSections.WhyHeading) is { } why)
            AnsiConsole.MarkupLine($"[grey]Why:[/] {Output.Esc(why.ReplaceLineEndings(" "))}");
        if (labels.Count > 0) AnsiConsole.MarkupLine($"[grey]Labels:[/] {Output.Esc(string.Join(", ", labels))}");
        foreach (var (milestone, direct) in milestones)
            AnsiConsole.MarkupLine($"[grey]Milestone:[/] {Output.Esc(milestone.Caption)} · {Output.Esc(milestone.State)}" + (direct ? "" : " [grey](through its parent)[/]"));
        if (work.IsWorking)
            AnsiConsole.MarkupLine($"[grey]Being worked:[/] {Output.Esc(work.Login ?? "unknown login")}{(work.Session is { } s ? Output.Esc($" ({s})") : "")}" +
                (work.Since is { } since ? $" [grey]since {Output.Esc(since)}[/]" : "") +
                (work.IsStale(DateTime.UtcNow) ? " [grey](stale: 'tickets ticket working' lets a successor claim it over)[/]" : ""));
        if (db.IdHistory(t.Id) is { Count: > 0 } former)
            AnsiConsole.MarkupLine($"[grey]Formerly:[/] {Output.Esc(string.Join(", ", former.Select(c => c.OldId)))}");
        if (description is not null)
        {
            AnsiConsole.MarkupLine("[bold]Description[/]");
            AnsiConsole.WriteLine(description);
        }
        foreach (var group in relations.GroupBy(r => r.Role))
        {
            AnsiConsole.MarkupLine($"[grey]{Output.Esc(Output.RoleHeading(group.Key))}:[/]");
            foreach (var r in group)
                AnsiConsole.MarkupLine($"  {Output.Esc(milestones.FirstOrDefault(x => x.Milestone.Id.Equals(r.Node.Id, StringComparison.OrdinalIgnoreCase)).Milestone is { } on ? $"{on.Caption} · milestone, {on.State}" : r.Node.Line)}" + (!string.Equals(r.Node.Repo, repo, StringComparison.OrdinalIgnoreCase) && r.Node.Repo is { } other ? $" [grey]({Output.Esc(other)})[/]" : ""));
        }
        foreach (var e in history)
            AnsiConsole.MarkupLine(e.Field == "description"
                // A description's history holds whole bodies; the line only says what happened (--json has them).
                ? $"  [grey]{Output.Esc(e.At)} description {(e.Old is null ? "added" : e.New is null ? "removed" : "edited")}[/]"
                : $"  [grey]{Output.Esc(e.At)} {Output.Esc(e.Field)}: {Output.Esc(e.Old ?? "")} → {Output.Esc(e.New ?? "")}[/]");
        if (notes.Count > 0)
        {
            AnsiConsole.MarkupLine($"{Output.Heading("Notes")} ({notes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
            foreach (var n in notes)
            {
                AnsiConsole.MarkupLine($"  [grey]{Output.Esc(n.At)} {Output.Esc(n.Author)}:[/]");
                foreach (var line in n.Markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')) AnsiConsole.WriteLine("    " + line);
            }
        }
        AnsiConsole.MarkupLine(commits.Count == 0 ? "[grey]No commits name it.[/]" : $"{Output.Heading("Commits")} ({commits.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        foreach (var c in commits) AnsiConsole.MarkupLine(Output.CommitLine(c));
        if (!string.IsNullOrEmpty(diff)) AnsiConsole.WriteLine(diff);
        return 0;
    }

    /// <summary><c>--versions</c> and <c>--version N</c> (M.TIX-T137): the ticket as it read at each save.</summary>
    private static int ShowVersions(TicketsDb db, Ticket t, Settings settings)
    {
        var versions = db.Versions(t.Id);
        static string When(DateTime at) => at.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        static object Json(TicketVersion v) => new
        {
            number = v.Number, at = When(v.At), repo = v.Repo, id = v.Ticket.Id, date = v.Ticket.Date, type = v.Ticket.Type, status = v.Ticket.Status,
            summary = v.Ticket.Summary, @ref = v.Ticket.Ref, approval = v.Approval, priority = v.Priority, assignee = v.Assignee, reserved = v.Reserved,
            links = v.Links.Select(l => new { from = l.From, kind = l.Kind, to = l.To, note = l.Note }), changed = v.Changed, recorded = v.Recorded,
        };
        if (settings.Version is not { } n)
        {
            if (settings.Json)
            {
                Console.WriteLine(JsonSerializer.Serialize(versions.Select(Json), new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            var table = new Table().Border(TableBorder.Rounded).AddColumns("#", "When (UTC)", "Status", "Approval", "Priority", "Changed");
            foreach (var v in versions)
                table.AddRow(v.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) + (v.Number == versions.Count ? " (now)" : ""), When(v.At),
                    Output.Esc(v.Ticket.Status), Output.Esc(v.Approval), v.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    v.Number == 1 ? "[grey]filed[/]" : Output.Esc(string.Join(", ", v.Changed)));
            AnsiConsole.MarkupLine($"[bold]{Output.Esc(t.Id)}[/]: {versions.Count} version(s)");
            AnsiConsole.Write(table);
            if (versions.Count > 0 && !versions[^1].Recorded)
                AnsiConsole.MarkupLine("[grey]Worked back from the ticket's history (this store doesn't keep every save); links are shown as they are now.[/]");
            return 0;
        }
        if (n > versions.Count) throw new ArgumentException($"{t.Id} has {versions.Count} version(s); there's no version {n}.");
        var shown = versions[n - 1];
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(Json(shown), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        string Mark(string field, string text) => shown.Changed.Contains(field) ? $"[black on yellow]{Output.Esc(text)}[/]" : Output.Esc(text);
        AnsiConsole.MarkupLine($"[bold]{Output.Esc(t.Id)}[/] version {n} of {versions.Count}{(n == versions.Count ? " (now)" : "")} · {When(shown.At)}" +
                               (n == 1 ? " · as filed" : $" · changed: {Output.Esc(string.Join(", ", shown.Changed))}"));
        AnsiConsole.MarkupLine($"{Mark("id", shown.Ticket.Id)} · {Mark("repo", shown.Repo)} · {Mark("type", shown.Ticket.Type)} · {Mark("status", shown.Ticket.Status)} · opened {Output.Esc(shown.Ticket.Date)}");
        AnsiConsole.MarkupLine(Mark("summary", shown.Ticket.Summary));
        AnsiConsole.MarkupLine($"[grey]Ref:[/] {Mark("ref", shown.Ticket.Ref)}");
        AnsiConsole.MarkupLine($"[grey]Approval:[/] {Mark("approval", shown.Approval)} · [grey]priority:[/] {Mark("priority", shown.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
        AnsiConsole.MarkupLine($"[grey]Assigned:[/] {Mark("assignee", shown.Assignee ?? "nobody")} · [grey]reserved:[/] {Mark("reserved", shown.Reserved.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
        if (shown.Changed.Contains("links")) AnsiConsole.MarkupLine("[black on yellow]Links changed:[/]");
        foreach (var l in shown.Links) AnsiConsole.MarkupLine(Output.LinkLine(l, shown.Ticket.Id));
        return 0;
    }
}

/// <summary>
/// <c>tickets ticket graph &lt;ID&gt;</c> (M.TIX-T83): the ticket's requires chains both ways as an indented tree, what blocks
/// it and what it blocks marked; plain text, so it reads the same to a screen reader.
/// </summary>
public sealed class TicketGraphCommand : Command<TicketGraphCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";

        [CommandOption("--json")]
        public bool Json { get; init; }

        [CommandOption("--format <FORMAT>")]
        [Description("text (default) | json | dot | mermaid: dot and mermaid export the neighbourhood --hops out, for Graphviz or a markdown page (M.TIX-T315).")]
        public string? Format { get; init; }

        [CommandOption("--hops <N>")]
        [Description("How many links out the neighbourhood reaches, any kind, either way (json nodes/edges, dot, mermaid). Default: 2.")]
        public int Hops { get; init; } = 2;

        public string EffectiveFormat => Format?.ToLowerInvariant() ?? (Json ? "json" : "text");

        public override ValidationResult Validate() =>
            EffectiveFormat is not ("text" or "json" or "dot" or "mermaid") ? ValidationResult.Error("--format must be text, json, dot or mermaid")
            : Json && Format is not null && EffectiveFormat != "json" ? ValidationResult.Error("--json and --format disagree")
            : Hops is < 1 or > 10 ? ValidationResult.Error("--hops is 1 to 10")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var (_, t) = db.Ticket(settings.Id) ?? throw new KeyNotFoundException($"No ticket {settings.Id}.");
        var names = db.Names();
        var graph = DependencyGraph.Build(t.Id, db.Tickets().Select(x => x.Ticket), db.AllLinks(), names);
        // The neighbourhood --hops out (M.TIX-T315): what the drawn graph, json's nodes/edges and the dot/mermaid exports hold.
        var whole = db.Graph();
        var weights = GraphWeight.Of(whole);
        var (hoodNodes, hoodEdges) = whole.Neighbourhood(t.Id, settings.Hops);
        if (settings.EffectiveFormat == "dot") { Console.Write(GraphExport.Dot(hoodNodes, hoodEdges, weights, t.Id)); return 0; }
        if (settings.EffectiveFormat == "mermaid") { Console.Write(GraphExport.Mermaid(hoodNodes, hoodEdges)); return 0; }
        if (settings.EffectiveFormat == "json")
        {
            static object Node(DependencyNode n) => new
            {
                id = n.Id, name = n.Name, depth = n.Depth, status = n.Status, summary = n.Summary, blocking = n.Blocking, repeat = n.Repeat, cycle = n.Cycle,
            };
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                id = graph.Id, name = names.GetValueOrDefault(t.Id), status = t.Status, summary = t.Summary, blockers = graph.Blockers, blocked = graph.Blocked,
                waitsFor = graph.Upstream.Select(Node), neededBy = graph.Downstream.Select(Node),
                parents = graph.Parents.Select(Node), children = graph.Children.Select(Node),
                hops = settings.Hops,
                nodes = hoodNodes.Select(n => new
                {
                    id = n.Id, name = n.Name, repo = n.Repo, type = n.Type, status = n.Status, summary = n.Summary, caption = n.Caption,
                    weight = weights.GetValueOrDefault(n.Id)?.Value ?? 0, why = weights.GetValueOrDefault(n.Id)?.Why ?? "", colour = GraphLayout.RepoColour(n.Repo),
                }),
                edges = hoodEdges.Select(e => new { from = e.From, to = e.To, kind = e.Kind, inverse = e.Inverse }),
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        var lines = graph.TextLines();
        AnsiConsole.MarkupLine($"[bold]{Output.Esc(lines[0])}[/]");
        void Side(string header, IReadOnlyList<DependencyNode> nodes, bool upstream)
        {
            AnsiConsole.MarkupLine($"[grey]{Output.Esc(header)}[/]");
            foreach (var n in nodes)
            {
                var text = Output.Esc(new string(' ', n.Depth * 2) + n.Text(upstream));
                AnsiConsole.MarkupLine(n.Blocking && !n.Repeat && !n.Cycle ? $"[red]{text}[/]" : n.IsOpen ? text : $"[grey]{text}[/]");
            }
        }
        Side(lines[1], graph.Upstream, upstream: true);
        Side(lines[2 + graph.Upstream.Count], graph.Downstream, upstream: false);
        // The part-of tree (M.TIX-T314): what it's part of and what's part of it, at any depth, when it has either.
        var at = 3 + graph.Upstream.Count + graph.Downstream.Count;
        if (graph.Parents.Count > 0) { Side(lines[at], graph.Parents, upstream: true); at += 1 + graph.Parents.Count; }
        if (graph.Children.Count > 0) Side(lines[at], graph.Children, upstream: false);
        return 0;
    }
}

public sealed class TicketCorrectCommand : Command<TicketCorrectCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";

        [CommandOption("--type <TYPE>")]
        [Description("feature | fix | chore | docs | interview")]
        public string? Type { get; init; }

        [CommandOption("--summary <TEXT>")]
        [Description("The reworded one-line summary (M.TIX-T73); the old wording stays in the ticket's history.")]
        public string? Summary { get; init; }

        [CommandOption("--name <TEXT>")]
        [Description("Set or change its short friendly name (M.TIX-T313; an empty one clears it); recorded in its history. Needs no --reason.")]
        public string? Name { get; init; }

        [CommandOption("--reason <TEXT>")]
        [Description("Why; kept in the ticket's history.")]
        public string Reason { get; init; } = "";

        public override ValidationResult Validate() =>
            string.IsNullOrWhiteSpace(Type) && string.IsNullOrWhiteSpace(Summary) && Name is null ? ValidationResult.Error("give --type, --summary, --name or several")
            : (!string.IsNullOrWhiteSpace(Type) || !string.IsNullOrWhiteSpace(Summary)) && string.IsNullOrWhiteSpace(Reason) ? ValidationResult.Error("--reason is required with --type or --summary")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        if (!string.IsNullOrWhiteSpace(settings.Type))
        {
            var t = db.CorrectType(settings.Id, settings.Type, settings.Reason);
            Console.WriteLine($"{t.Id} type {t.Type}");
        }
        if (!string.IsNullOrWhiteSpace(settings.Summary))
        {
            var t = db.CorrectSummary(settings.Id, settings.Summary, settings.Reason);
            Console.WriteLine($"{t.Id} summary: {t.Summary}");
        }
        if (settings.Name is not null)
        {
            var changed = db.SetName(settings.Id, settings.Name);
            var id = db.Ticket(settings.Id)!.Value.Ticket.Id;
            Console.WriteLine(!changed ? $"{id} name unchanged" : db.Name(id) is { } now ? $"{id} name: {now}" : $"{id} name cleared");
        }
        Db.Rerender(db, settings);
        return 0;
    }
}

public sealed class TicketReassignCommand : Command<TicketReassignCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";

        [CommandArgument(1, "<NEW-ID>")]
        [Description("The new ID: the repo's code and a number never used before.")]
        public string NewId { get; init; } = "";

        [CommandOption("--reason <TEXT>")]
        [Description("Why; kept forever in the ID history and the ticket's own history.")]
        public string Reason { get; init; } = "";
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var old = db.Ticket(settings.Id)?.Ticket.Id ?? settings.Id;
        var t = db.ReassignTicketId(settings.Id, settings.NewId, settings.Reason);
        Db.Rerender(db, settings);
        Console.WriteLine($"{old} -> {t.Id}");
        return 0;
    }
}

public sealed class TicketLinkCommand : Command<TicketLinkCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<FROM>")]
        public string From { get; init; } = "";

        [CommandArgument(1, "<KIND>")]
        [Description("requires (FROM waits for TO) | part-of (FROM is TO's child) | related | follow-up-of | supersedes | duplicates | implements, or read from the other end: required-by | parent-of | contains | child-of | followed-up-by | superseded-by | duplicated-by | implemented-by. Ends may be in different repos.")]
        public string Kind { get; init; } = "";

        [CommandArgument(2, "<TO>")]
        public string To { get; init; } = "";

        [CommandOption("--remove")]
        public bool Remove { get; init; }

        [CommandOption("--note <TEXT>")]
        public string? Note { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        if (settings.Remove)
        {
            var gone = db.RemoveLink(settings.From, settings.To, settings.Kind);
            Console.WriteLine(gone ? $"removed {settings.From} {settings.Kind} {settings.To}" : "no such link");
            return gone ? 0 : 1;
        }
        var linked = db.AddLink(settings.From, settings.To, settings.Kind, settings.Note);
        Db.Rerender(db, settings);
        // An active milestone's scope is locked (M.TIX-T347): the link isn't made until its owner approves the addition.
        Console.WriteLine(linked ? $"{settings.From} {settings.Kind} {settings.To}"
            : "Not linked: the milestone is active, so its scope is locked. The addition is waiting for the owner's approval " +
              "(tickets milestone approve <ID> <ITEM> --by <WHO>); 'tickets milestone show <ID>' lists it.");
        return 0;
    }
}

public sealed class StoryListCommand : Command<StoryListCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--repo <NAME>")]
        public string? Repo { get; init; }

        [CommandOption("--status <STATUS>")]
        [Description("done | partial | planned")]
        public string? Status { get; init; }

        [CommandOption("--json")]
        public bool Json { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var stories = db.Stories(settings.Repo).Where(s => settings.Status is null || s.Status == settings.Status).ToList();
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(stories, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        var table = new Table().Border(TableBorder.Rounded).AddColumns("Repo", "ID", "", "Epic", "Story");
        foreach (var s in stories)
            table.AddRow(Output.Esc(s.Repo), Output.Esc(s.Id), s.Glyph ?? "", Output.Esc(s.Epic ?? s.Section ?? ""),
                Output.Esc(s.Text.Length > 110 ? s.Text[..110] + "…" : s.Text));
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"[grey]{stories.Count} stor{(stories.Count == 1 ? "y" : "ies")}[/]");
        return 0;
    }
}

public sealed class StoryShowCommand : Command<StoryShowCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var found = db.Story(settings.Id);
        if (found.Count == 0) throw new KeyNotFoundException($"No story {settings.Id}.");
        foreach (var s in found)
        {
            AnsiConsole.MarkupLine($"[bold]{Output.Esc(s.Id)}[/] {s.Glyph} {Output.Esc(s.Suffix)} · {Output.Esc(s.Repo)} · {Output.Esc(s.Epic is null ? s.Section ?? "" : "Epic " + s.Epic)}");
            AnsiConsole.WriteLine(s.Text);
            if (s.Evidence is { } e) AnsiConsole.MarkupLine($"[grey]Evidence:[/] {Output.Esc(e)}");
        }
        // By the ID it has now: a former ID (a recoded repo's) finds the story, but its links moved to the new one.
        var id = found[0].Id;
        foreach (var l in db.Links(id)) AnsiConsole.MarkupLine(Output.LinkLine(l, id));
        return 0;
    }
}

public sealed class StoryStatusCommand : Command<StoryStatusCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";

        [CommandArgument(1, "<STATUS>")]
        [Description("done | partial | planned")]
        public string Status { get; init; } = "";

        [CommandOption("--repo <NAME>")]
        [Description("When more than one repo has a story with this ID.")]
        public string? Repo { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        Console.Error.WriteLine("Story writes are frozen: new planning goes through ticket levels now. File it with 'tickets ticket new --level story' instead.");
        return 1;
    }
}

public sealed class StoryNewCommand : Command<StoryNewCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandOption("--epic <KEY>")]
        public string Epic { get; init; } = "";

        [CommandOption("--text <TEXT>")]
        [Description("The story, e.g. 'As a user, I can …, so …'.")]
        public string Text { get; init; } = "";

        [CommandOption("--status <STATUS>")]
        [Description("planned (default) | partial | done")]
        public string Status { get; init; } = "planned";
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        Console.Error.WriteLine("Story writes are frozen: new planning goes through ticket levels now. File it with 'tickets ticket new --level story' instead.");
        return 1;
    }
}

public sealed class StoryEditCommand : Command<StoryEditCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        public string Id { get; init; } = "";

        [CommandOption("--text <TEXT>")]
        public string Text { get; init; } = "";

        [CommandOption("--repo <NAME>")]
        [Description("When more than one repo has a story with this ID.")]
        public string? Repo { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        Console.Error.WriteLine("Story writes are frozen: new planning goes through ticket levels now. File it with 'tickets ticket new --level story' instead.");
        return 1;
    }
}

public sealed class EpicNewCommand : Command<EpicNewCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandOption("--key <KEY>")]
        [Description("The epic's letter (or short key), e.g. F.")]
        public string Key { get; init; } = "";

        [CommandOption("--title <TEXT>")]
        public string Title { get; init; } = "";
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        Console.Error.WriteLine("Epic writes are frozen: new planning goes through ticket levels now. File it with 'tickets ticket new --level epic' instead.");
        return 1;
    }
}

public sealed class BacklogAddCommand : Command<BacklogAddCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandOption("--text <TEXT>")]
        public string Text { get; init; } = "";
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        Console.Error.WriteLine("Backlog writes are frozen: new planning goes through ticket levels now. File it with 'tickets ticket new --level' instead.");
        return 1;
    }
}