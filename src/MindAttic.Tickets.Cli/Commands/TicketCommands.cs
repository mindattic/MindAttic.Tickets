using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

public sealed class TicketNewCommand : Command<TicketNewCommand.Settings>
{
    private const string SourceAuto = "auto";

    public sealed class Settings : RepoSettings
    {
        [CommandOption("--type <TYPE>")]
        [Description("feature | fix | chore | docs | interview")]
        public string Type { get; init; } = "";

        [CommandOption("--summary <TEXT>")]
        [Description("One line: what changed and why.")]
        public string Summary { get; init; } = "";

        [CommandOption("--ref <TEXT>")]
        [Description("Story ID, test name and/or commit hash.")]
        public string? Ref { get; init; }

        [CommandOption("--status <STATUS>")]
        [Description("open (default) | closed | wont-do")]
        public string Status { get; init; } = TicketRules.Open;

        [CommandOption("--name <TEXT>")]
        [Description("Its short friendly name (2-6 words), shown beside its ID in lists, graphs and the Orchestrator (M.TIX-T313).")]
        public string? Name { get; init; }

        [CommandOption("--description <TEXT>")]
        [Description("Its markdown description, kept apart from the one-line summary.")]
        public string? Description { get; init; }

        [CommandOption("--description-file <PATH>")]
        [Description("Read the markdown description from this file.")]
        public string? DescriptionFile { get; init; }

        [CommandOption("--template")]
        [Description("Start the description from the type's template (fix: symptom, cause, test; feature: story, acceptance); 'tickets ticket template TYPE' prints it.")]
        public bool Template { get; init; }

        [CommandOption("--parent <ID>")]
        [Description("Link the new ticket part-of this one; it inherits the parent's priority (M.TIX-T387) and starts proposed unless --approved (M.TIX-T388).")]
        public string? Parent { get; init; }

        [CommandOption("--approved")]
        [Description("Start it approved for work (M.TIX-T388); without it, a ticket filed with --parent is a proposed follow-up.")]
        public bool Approved { get; init; }

        [CommandOption("--level <LEVEL>")]
        [Description("epic | feature | story | task: its one level: label (M.TIX-T362).")]
        public string? Level { get; init; }

        [CommandOption("--source <SOURCE>")]
        [Description("auto: an agent filed it unasked; labels it source:auto (M.TIX-T389).")]
        public string? Source { get; init; }

        public override ValidationResult Validate() =>
            Level is not null && TicketsDb.NormalizeLevel(Level) is null ? ValidationResult.Error($"--level must be one of {string.Join(", ", TicketsDb.Levels)}")
            : Source is not null && Source != SourceAuto ? ValidationResult.Error($"--source must be {SourceAuto}")
            : !TicketRules.Types.Contains(Type) ? ValidationResult.Error($"--type must be one of {string.Join(", ", TicketRules.Types)}")
            : string.IsNullOrWhiteSpace(Summary) ? ValidationResult.Error("--summary is required")
            : (Description is not null ? 1 : 0) + (DescriptionFile is not null ? 1 : 0) + (Template ? 1 : 0) > 1
                ? ValidationResult.Error("--description, --description-file and --template: pick one")
            : !TicketRules.Statuses.Contains(Status) ? ValidationResult.Error($"--status must be one of {string.Join(", ", TicketRules.Statuses)}")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using (var db = TicketsDb.OpenIfMigrated(settings.Workspace.Root))
            if (db is not null)
            {
                WarnOfDuplicates(settings, db.Tickets(repo.Name));
                var description = settings.Template ? TicketTemplates.For(settings.Type)
                    : settings.Description ?? (settings.DescriptionFile is { } path ? File.ReadAllText(path) : null);
                var newId = db.Add(repo.Name, settings.Type, settings.Status, settings.Summary, settings.Ref ?? "", description: description, name: settings.Name).Id;
                if (settings.Level is { } level) db.SetLevel(newId, level);
                if (settings.Source is { } source) db.AddLabels(newId, ["source:" + source]);
                if (settings.Parent is { } parent)
                {
                    db.AddLink(newId, parent, "part-of", null);
                    db.SetPriority(newId, db.QueueState(parent).Priority);
                }
                else if (TicketsDb.NormalizeLevel(settings.Level) != TicketsDb.LevelEpic)
                {
                    // M.TIX-T539: every non-epic ticket names its parent when filed; one that doesn't (by hand or by
                    // automation that can't say which feature it belongs to) is seated under the repo's Intake feature
                    // and flagged, not left an orphan the comb keeps finding.
                    db.SeatInIntake(repo.Name, newId);
                    // Stderr, not stdout: stdout stays just the new ID, which scripts (and WarnOfDuplicates' callers) parse.
                    Console.Error.WriteLine($"{newId} filed with no --parent: seated under {repo.Name}'s Intake feature and labelled '{TicketsDb.NeedsParentLabel}'. " +
                        $"Move it with 'tickets ticket link {newId} part-of <ID>' and 'tickets ticket label remove {newId} {TicketsDb.NeedsParentLabel}'.");
                }
                if (settings.Approved) db.Approve(newId);
                Console.WriteLine(newId);
                Db.Rerender(db, settings);
                return 0;
            }
        if (!File.Exists(repo.StoriesPath))
            throw new InvalidOperationException($"{repo.Name} has no docs/USER_STORIES.md; run 'tickets repos rollout --apply' first.");
        if (settings.Description is not null || settings.DescriptionFile is not null || settings.Template || settings.Name is not null || settings.Parent is not null || settings.Level is not null || settings.Approved || settings.Source is not null)
            throw new InvalidOperationException("Descriptions, names, parents, levels, approval and labels live in the ticket database; this workspace hasn't been migrated to it.");

        var file = StoryFile.Load(repo.StoriesPath);
        WarnOfDuplicates(settings, file.Tickets.Select(t => (repo.Name, t)));
        var added = file.Add(settings.Type, settings.Status, settings.Summary, settings.Ref ?? "");
        file.Save();
        Console.WriteLine(added.Id);
        return 0;
    }

    /// <summary>
    /// Warns (on stderr, so stdout stays just the new ID) when an open ticket in the repo already reads like this one
    /// (M.TIX-T88). It still files: logging finished work as closed skips the check.
    /// </summary>
    private static void WarnOfDuplicates(Settings settings, IEnumerable<(string Repo, Ticket Ticket)> existing)
    {
        if (settings.Status != TicketRules.Open) return;
        var similar = TicketSimilarity.Similar(settings.Summary, existing);
        if (similar.Count == 0) return;
        Console.Error.WriteLine($"warning: {similar.Count} open ticket(s) read like this one; filing it anyway:");
        foreach (var s in similar)
            Console.Error.WriteLine($"  {s.Ticket.Id} ({s.Score:P0} alike) {s.Ticket.Summary}");
    }
}

/// <summary><c>tickets ticket template TYPE</c> (M.TIX-T88): prints the description template for a ticket type.</summary>
public sealed class TicketTemplateCommand : Command<TicketTemplateCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<TYPE>")]
        [Description("feature | fix | chore | docs | interview")]
        public string Type { get; init; } = "";

        public override ValidationResult Validate() =>
            TicketRules.Types.Contains(Type) ? ValidationResult.Success()
                : ValidationResult.Error($"TYPE must be one of {string.Join(", ", TicketRules.Types)}");
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        Console.Write(TicketTemplates.For(settings.Type));
        return 0;
    }
}

/// <summary><c>tickets ticket describe ID</c> (M.TIX-T73): sets, replaces or clears a ticket's markdown description.</summary>
public sealed class TicketDescribeCommand : Command<TicketDescribeCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Ticket ID, e.g. M.LNCH-T5.")]
        public string Id { get; init; } = "";

        [CommandOption("--text <TEXT>")]
        [Description("The markdown description.")]
        public string? Text { get; init; }

        [CommandOption("--file <PATH>")]
        [Description("Read the markdown description from this file.")]
        public string? File { get; init; }

        [CommandOption("--stdin")]
        [Description("Read the markdown description from standard input.")]
        public bool Stdin { get; init; }

        [CommandOption("--clear")]
        [Description("Remove the description.")]
        public bool Clear { get; init; }

        public override ValidationResult Validate() =>
            (Text is not null ? 1 : 0) + (File is not null ? 1 : 0) + (Stdin ? 1 : 0) + (Clear ? 1 : 0) != 1
                ? ValidationResult.Error("give exactly one of --text, --file, --stdin or --clear")
                : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var body = settings.Clear ? null : settings.Text ?? (settings.Stdin ? Console.In.ReadToEnd() : System.IO.File.ReadAllText(settings.File!));
        var changed = db.SetDescription(settings.Id, body);
        var id = db.Ticket(settings.Id)!.Value.Ticket.Id;
        Console.WriteLine(!changed ? $"{id} description unchanged" : db.Description(id) is null ? $"{id} description cleared" : $"{id} description set");
        return 0;
    }
}

public sealed class TicketCloseCommand : Command<TicketCloseCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Ticket ID, e.g. M.LNCH-T5.")]
        public string Id { get; init; } = "";

        [CommandOption("--ref <TEXT>")]
        [Description("Story ID, test name and/or commit hash. Keeps the existing Ref when omitted. 'staged' or 'HEAD' (any case, M.TIX-T635) also folds the regenerated docs/USER_STORIES.md into that same commit: 'staged' stages it for whatever commit you make next; 'HEAD' stages it and amends the current commit (refused instead, left staged, if HEAD is already on its remote tracking branch). 'HEAD' is also resolved to the real commit hash as the Ref, not stored as the word 'HEAD'.")]
        public string? Ref { get; init; }

        [CommandOption("--wont-do")]
        [Description("Close as wont-do instead of closed.")]
        public bool WontDo { get; init; }

        [CommandOption("--status <STATUS>")]
        [Description("closed | wont-do. Same as --wont-do; accepted so a mistyped --status doesn't silently close as 'closed' instead.")]
        public string? Status { get; init; }

        [CommandOption("--with-children")]
        [Description("Close its open part-of children (at any depth) first, with the same status and ref. Without it, a ticket with open children is refused.")]
        public bool WithChildren { get; init; }

        [CommandOption("--handoff <TEXT>")]
        [Description("Record this ticket's handoff as it closes (M.TIX-T626): what was built, its interfaces, where it lives, what the tier above needs to know. Same as a separate 'tickets ticket note <ID> \"Handoff: ...\"'; 'tickets assemble <membrane>' gathers its siblings'.")]
        public string? Handoff { get; init; }

        public override ValidationResult Validate()
        {
            if (Status is null) return ValidationResult.Success();
            if (Status != TicketRules.Closed && Status != TicketRules.WontDo)
                return ValidationResult.Error($"--status must be '{TicketRules.Closed}' or '{TicketRules.WontDo}'");
            if (WontDo && Status != TicketRules.WontDo)
                return ValidationResult.Error("--status and --wont-do disagree");
            return ValidationResult.Success();
        }

        internal bool IsWontDo => WontDo || Status == TicketRules.WontDo;
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var status = settings.IsWontDo ? TicketRules.WontDo : TicketRules.Closed;
        using (var db = TicketsDb.OpenIfMigrated(settings.Workspace.Root))
            if (db is not null)
            {
                // M.TIX-T635 (R21/R33): a repo path, for folding the regenerated view into this close's own commit,
                // found before closing (the ticket's own repo, not --repo: a ticket ID is unique across the workspace).
                var repoName = db.Ticket(settings.Id)?.Repo;
                var repoPath = repoName is not null ? settings.Workspace.Find(repoName)?.Path : null;
                var foldMode = settings.Ref is { Length: > 0 } r && (r.Equals("staged", StringComparison.OrdinalIgnoreCase) || r.Equals("HEAD", StringComparison.OrdinalIgnoreCase)) ? r : null;
                var foldRequested = foldMode is not null && repoPath is not null;
                // "staged" is the Ref itself and goes in before the render, so the view staged for the caller's commit
                // already shows it and the next render has nothing to change (M.TIX-T992). "HEAD" is resolved further
                // down, once the fold is done: amending HEAD changes its hash, so resolving it any earlier would record a
                // hash the amend immediately orphans.
                var staged = foldRequested && foldMode!.Equals("staged", StringComparison.OrdinalIgnoreCase);
                var closeRef = !foldRequested ? settings.Ref : staged ? "staged" : null;
                var (closed, withheld) = db.CloseTree(settings.Id, status, closeRef, settings.WithChildren, MeshFence.Load());
                if (settings.Handoff is { Length: > 0 } handoff)
                    db.AddNote(settings.Id, TicketNoteCommand.DefaultAuthor(), "Handoff: " + handoff);
                // db.Render directly, not the void-returning Db.Rerender helper: M.TIX-T635 needs to know which repos
                // actually changed, to fold only a real change into a commit (and not waste an empty amend).
                var rewritten = db.Render(settings.Workspace);
                foreach (var c in closed)
                    Console.WriteLine(c.Ref == TicketsDb.ChildrenDoneRef ? $"{c.Id} {c.Status} ({TicketsDb.ChildrenDoneRef})" : $"{c.Id} {c.Status}");
                // A container's last part closed, but it stays open: no membrane among its parts yet (M.TIX-T630).
                foreach (var w in withheld)
                    Console.WriteLine($"{w.Id} stays open: {w.Reason}");
                if (foldRequested)
                {
                    var fold = rewritten.Contains(repoName, StringComparer.OrdinalIgnoreCase)
                        ? CloseCommitFold.Apply(repoPath!, foldMode!, ["docs/USER_STORIES.md"])
                        : new CloseCommitFold(CloseCommitOutcome.Unchanged);
                    var finalRef = CloseCommitFold.ResolveReference(repoPath!, foldMode!);
                    if (!staged) db.SetRef(settings.Id, finalRef);
                    switch (fold.Outcome)
                    {
                        case CloseCommitOutcome.Staged: Console.WriteLine($"{repoName}'s regenerated docs/USER_STORIES.md is staged for your next commit."); break;
                        case CloseCommitOutcome.Amended: Console.WriteLine($"{repoName}'s regenerated docs/USER_STORIES.md is folded into its commit ({finalRef}); no second commit needed."); break;
                        case CloseCommitOutcome.Refused: Console.Error.WriteLine($"{repoName}'s regenerated docs/USER_STORIES.md couldn't be folded into its commit: {fold.Reason}. It's an ordinary uncommitted change instead."); break;
                        case CloseCommitOutcome.Unchanged: break;
                    }
                }
                return 0;
            }
        var repo = settings.ResolveRepo();
        var file = StoryFile.Load(repo.StoriesPath);
        var t = file.Close(settings.Id, status, settings.Ref);
        file.Save();
        Console.WriteLine($"{t.Id} {t.Status}");
        return 0;
    }
}

public sealed class TicketReopenCommand : Command<TicketReopenCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Ticket ID, e.g. M.LNCH-T5.")]
        public string Id { get; init; } = "";

        [CommandOption("--reason <TEXT>")]
        [Description("Why it's open again; recorded in its history.")]
        public string? Reason { get; init; }

        [CommandOption("--with-parents")]
        [Description("Also reopen the part-of ancestors that closing it rolled up (closed with ref 'children done'). Without it they stay closed; reopen them one by one.")]
        public bool WithParents { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = TicketsDb.OpenIfMigrated(settings.Workspace.Root);
        if (db is null)
        {
            Console.Error.WriteLine("Reopening needs the ticket database; run 'tickets db migrate' first.");
            return 1;
        }
        var reopened = db.Reopen(settings.Id, settings.Reason, settings.WithParents);
        Db.Rerender(db, settings);
        foreach (var t in reopened) Console.WriteLine($"{t.Id} open");
        return 0;
    }
}

public sealed class TicketListCommand : Command<TicketListCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--repo <NAME>")]
        [Description("Only this repo. Default: every repo.")]
        public string? Repo { get; init; }

        [CommandOption("--status <STATUS>")]
        public string? Status { get; init; }

        [CommandOption("--type <TYPE>")]
        public string? Type { get; init; }

        [CommandOption("--since <YYYY-MM-DD>")]
        [Description("Only tickets dated on or after this day.")]
        public string? Since { get; init; }

        [CommandOption("--query <QUERY>")]
        [Description("A ticket query: repo:NAME|CODE type:fix status:open label:ui approval:approved and free text ('quoted' to keep spaces); commas give alternatives (status:open,wont-do), a leading - negates (-type:chore; a query that starts with one is passed as --query=-type:chore), * is a wildcard in repo and label.")]
        public string? Query { get; init; }

        [CommandOption("--filter <NAME>")]
        [Description("A saved filter's query (see 'tickets filter list'); combined with --query when both are given.")]
        public string? Filter { get; init; }

        [CommandOption("--label <LABEL>")]
        [Description("Only tickets with this label (repeatable: tickets with every one named). A component is a 'component:' label.")]
        public string[] Label { get; init; } = [];

        [CommandOption("--unplanned")]
        [Description("Open leaves that still need a plan pass or a split: no open part-of children, not an epic, level not task (M.TIX-T365).")]
        public bool Unplanned { get; init; }

        [CommandOption("--containers")]
        [Description("Open tickets that have at least one open part-of child (M.TIX-T365).")]
        public bool Containers { get; init; }

        [CommandOption("--json")]
        public bool Json { get; init; }

        [CommandOption("--format <FORMAT>")]
        [Description("table (default) | json | csv | md: csv and md export the filtered list (M.TIX-T87).")]
        public string? Format { get; init; }

        [CommandOption("--output <PATH>")]
        [Description("Write the list to this file (UTF-8) instead of standard output; its extension (.csv, .md) picks the format when --format isn't given.")]
        public string? Output { get; init; }

        /// <summary>The format asked for: --format, else --json, else the --output file's extension, else table.</summary>
        internal string EffectiveFormat =>
            Format?.Trim().ToLowerInvariant() is { Length: > 0 } f ? (f == "markdown" ? TicketExport.Markdown : f)
            : Json ? "json"
            : Output is not null && TicketExport.FormatOf(Output) is { } byExt ? byExt
            : "table";

        public override ValidationResult Validate() =>
            Label.FirstOrDefault(l => TicketsDb.NormalizeLabel(l) is null) is { } bad
                ? ValidationResult.Error($"--label \"{bad}\" isn't a label (a letter or digit first, then letters, digits and - _ . : /)")
            : EffectiveFormat is not ("table" or "json" or TicketExport.Csv or TicketExport.Markdown)
                ? ValidationResult.Error("--format must be table, json, csv or md")
            : Json && Format is not null && EffectiveFormat != "json"
                ? ValidationResult.Error("--json and --format disagree")
            : Output is not null && EffectiveFormat == "table"
                ? ValidationResult.Error("--output needs --format json, csv or md (or a .csv or .md file name)")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repos = settings.Workspace.Repos();
        if (!string.IsNullOrWhiteSpace(settings.Repo))
            repos = [.. repos.Where(r => r.Name.Equals(settings.Repo, StringComparison.OrdinalIgnoreCase))];

        // Labels live only in the ticket database (M.TIX-T74).
        IReadOnlyDictionary<string, IReadOnlyList<string>> labels;
        IReadOnlyDictionary<string, string> names; // friendly names (M.TIX-T313), likewise only in the database
        HashSet<string> containers = new(StringComparer.OrdinalIgnoreCase); // open tickets with an open part-of child (M.TIX-T365)
        TicketGraph? graph = null; // for --json's parent and epic (M.TIX-T389)
        using (var db = TicketsDb.OpenIfMigrated(settings.Workspace.Root))
        {
            if (settings.EffectiveFormat == "json") graph = db?.Graph();
            labels = db?.AllLabels() ?? (settings.Label.Length > 0
                ? throw new InvalidOperationException("Labels live in the ticket database, and this workspace isn't migrated to it yet; run 'tickets db migrate'.")
                : new Dictionary<string, IReadOnlyList<string>>());
            names = db?.Names() ?? new Dictionary<string, string>();
            if (settings.Unplanned || settings.Containers)
                containers = db?.OpenContainerIds() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        IReadOnlyList<string> LabelsOf(string id) => labels.TryGetValue(id, out var l) ? l : [];
        var wanted = settings.Label.Select(l => TicketsDb.NormalizeLabel(l)!).ToList();

        var rows = WorkspaceTickets.All(repos)
            .Where(x => settings.Status is null || x.Ticket.Status == settings.Status)
            .Where(x => settings.Type is null || x.Ticket.Type == settings.Type)
            .Where(x => settings.Since is null || string.CompareOrdinal(x.Ticket.Date, settings.Since) >= 0)
            .Where(x => wanted.All(LabelsOf(x.Ticket.Id).Contains))
            .Where(x => !settings.Containers || (x.Ticket.Status == TicketRules.Open && containers.Contains(x.Ticket.Id)))
            .Where(x => !settings.Unplanned || (x.Ticket.Status == TicketRules.Open && !containers.Contains(x.Ticket.Id)
                && TicketsDb.LevelOf(LabelsOf(x.Ticket.Id)) is not (TicketsDb.LevelTask or TicketsDb.LevelEpic)
                && !LabelsOf(x.Ticket.Id).Contains(TicketsDb.LevelEpic)))
            .ToList();

        if (!string.IsNullOrWhiteSpace(settings.Query) || !string.IsNullOrWhiteSpace(settings.Filter))
        {
            using var db = TicketsDb.OpenIfMigrated(settings.Workspace.Root);
            var text = settings.Query ?? "";
            if (!string.IsNullOrWhiteSpace(settings.Filter))
            {
                if (db is null) throw new InvalidOperationException("Saved filters live in the ticket database, and this workspace isn't migrated yet.");
                var saved = db.FindFilter(settings.Filter)
                    ?? throw new KeyNotFoundException($"No saved filter '{settings.Filter}'; 'tickets filter list' shows them.");
                text = saved.Query + " " + text;
            }
            var query = TicketQuery.Parse(text);
            // Approval and labels live only in the database; before migration every ticket is proposed and unlabelled.
            var states = db?.QueueStates();
            rows = [.. rows.Where(x => query.Matches(new TicketFacts(x.Repo.Name, x.Ticket,
                states is not null && states.TryGetValue(x.Ticket.Id, out var s) ? s.Approval : TicketsDb.Proposed,
                labels.GetValueOrDefault(x.Ticket.Id))))];
        }

        var format = settings.EffectiveFormat;
        if (format != "table")
        {
            var text = format == "json"
                ? JsonSerializer.Serialize(rows.Select(x => new
                {
                    repo = x.Repo.Name, id = x.Ticket.Id, name = names.GetValueOrDefault(x.Ticket.Id), date = x.Ticket.Date, type = x.Ticket.Type,
                    status = x.Ticket.Status, summary = x.Ticket.Summary, @ref = x.Ticket.Ref, labels = LabelsOf(x.Ticket.Id),
                    level = TicketsDb.LevelOf(LabelsOf(x.Ticket.Id)),
                    parent = graph?.Parents(x.Ticket.Id).FirstOrDefault()?.Id,
                    epic = graph is null ? null : TicketsDb.EpicAncestor(graph, labels, x.Ticket.Id),
                }), new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine
                : TicketExport.Write(format, rows.Select(x => new ExportRow(x.Repo.Name, x.Ticket, LabelsOf(x.Ticket.Id))));
            if (settings.Output is { } path)
            {
                File.WriteAllText(path, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: format == TicketExport.Csv));
                // stderr, so a pipeline reading stdout sees nothing but the export.
                Console.Error.WriteLine($"{rows.Count} ticket(s) written to {Path.GetFullPath(path)}");
            }
            else Console.Write(text);
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumns("Repo", "ID", "Date", "Type", "Status", "Name", "Labels");
        foreach (var x in rows)
        {
            var status = x.Ticket.Status switch
            {
                TicketRules.Open => "[yellow]open[/]",
                TicketRules.Closed => "[green]closed[/]",
                _ => $"[grey]{Output.Esc(x.Ticket.Status)}[/]",
            };
            table.AddRow(Output.Esc(x.Repo.Name), Output.Esc(x.Ticket.Id), Output.Esc(x.Ticket.Date),
                Output.Esc(x.Ticket.Type), status, Output.Name(names.GetValueOrDefault(x.Ticket.Id), x.Ticket.Summary), Output.Esc(string.Join(", ", LabelsOf(x.Ticket.Id))));
        }
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"[grey]{rows.Count} ticket(s)[/]");
        return 0;
    }
}

public sealed class TicketVerifyCommand : Command<RepoSettings>
{
    public override int Execute(CommandContext context, RepoSettings settings)
    {
        var repo = settings.ResolveRepo();
        using (var db = TicketsDb.OpenIfMigrated(settings.Workspace.Root))
            if (db is not null)
            {
                // Append-only is enforced by the database itself; what's left to check is the data.
                // A requires-cycle is reported per member as "<id>: requires itself through a cycle"; keep the ones whose
                // member is this repo's ticket, story or epic (every member reports, so any cycle touching the repo shows).
                const string cycle = ": requires itself through a cycle";
                const string partCycle = ": is part of itself through a cycle"; // M.TIX-T314, followed by the cycle's path
                var repoCode = db.Repos().FirstOrDefault(r => string.Equals(r.Name, repo.Name, StringComparison.OrdinalIgnoreCase)).Code;
                bool InRepo(string id) =>
                    string.Equals(db.Ticket(id)?.Repo, repo.Name, StringComparison.OrdinalIgnoreCase)
                    || db.Story(id).Any(s => string.Equals(s.Repo, repo.Name, StringComparison.OrdinalIgnoreCase))
                    || (repoCode is { Length: > 0 } && id.StartsWith(repoCode + "-", StringComparison.OrdinalIgnoreCase));
                var found = db.Check().Where(p => p.EndsWith(cycle, StringComparison.Ordinal)
                    ? InRepo(p[..^cycle.Length])
                    : p.Contains(partCycle, StringComparison.Ordinal) ? InRepo(p[..p.IndexOf(partCycle, StringComparison.Ordinal)])
                    : p.StartsWith(repo.Name + ": ", StringComparison.OrdinalIgnoreCase) || !p.Contains(": ", StringComparison.Ordinal) || p.StartsWith("link ", StringComparison.Ordinal)).ToList();
                // And their versions (M.TIX-T137): the history every version is read from.
                found.AddRange(db.CheckVersions(repo.Name));
                foreach (var p in found) AnsiConsole.MarkupLine($"[red]{Output.Esc(p)}[/]");
                // The node graph's warnings (M.TIX-T314), shown but not failing: a closed parent with open children.
                foreach (var w in db.GraphWarnings(repo.Name)) AnsiConsole.MarkupLine($"[yellow]{Output.Esc(w)}[/]");
                if (found.Count == 0)
                    AnsiConsole.MarkupLine($"[green]{Output.Esc(repo.Name)}: tickets OK[/] ({db.Tickets(repo.Name).Count}; " +
                                           (db.IsVersioned() ? "every save kept" : "versions worked back from their history") + ")");
                return found.Count == 0 ? 0 : 1;
            }
        if (!File.Exists(repo.StoriesPath)) { AnsiConsole.MarkupLine($"[red]{Output.Esc(repo.Name)}: no docs/USER_STORIES.md[/]"); return 1; }

        var now = StoryFile.Load(repo.StoriesPath);
        var problems = new List<string>();
        if (now.Code is not { } code) problems.Add("no 'code:' front-matter");
        else if (!now.HasTicketsSection) problems.Add("no '## Tickets' section");
        else
        {
            if (!now.TicketsSectionIsLast) problems.Add("'## Tickets' isn't the last section");
            problems.AddRange(TicketRules.Validate(code, now.Tickets));

            var committed = Git.Run(repo.Path, "show", $"HEAD:{StoryFile.RelativePath}");
            if (committed.Ok)
                problems.AddRange(TicketRules.CheckAppendOnly(StoryFile.Parse(committed.Output).Tickets, now.Tickets));
        }

        foreach (var p in problems) AnsiConsole.MarkupLine($"[red]{Output.Esc(repo.Name)}:[/] {Output.Esc(p)}");
        if (problems.Count == 0) AnsiConsole.MarkupLine($"[green]{Output.Esc(repo.Name)}: tickets OK[/] ({now.Tickets.Count})");
        return problems.Count == 0 ? 0 : 1;
    }
}

public sealed class CodesCheckCommand : Command<WorkspaceSettings>
{
    public override int Execute(CommandContext context, WorkspaceSettings settings)
    {
        var problems = WorkspaceTickets.Check(settings.Workspace.Repos());
        foreach (var p in problems) AnsiConsole.MarkupLine($"[yellow]{Output.Esc(p.Repo)}:[/] {Output.Esc(p.Message)}");
        AnsiConsole.MarkupLine(problems.Count == 0 ? "[green]No problems.[/]" : $"[grey]{problems.Count} problem(s)[/]");
        return problems.Count == 0 ? 0 : 1;
    }
}
