using MindAttic.Tickets.Cli.Commands;
using Spectre.Console.Cli;

// Box-drawing table borders and the em dashes in ticket text need UTF-8 on a Windows console.
Console.OutputEncoding = System.Text.Encoding.UTF8;

// Each command reads from data/Tickets.db once it's brought up to the server, not query by query across the link (M.TIX-T734).
MindAttic.Tickets.Data.TicketsDb.ReadsFromCopy = true;
MindAttic.Tickets.Data.TicketsTrace.Write("start");

var app = new CommandApp();
app.Configure(config =>
{
    config.SetApplicationName("tickets");
    config.PropagateExceptions();
    // An option a command doesn't declare (a typo, or one that belongs to a sibling command) is a
    // CommandParseException naming it, not a silent no-op — see M.TIX-T51.
    config.UseStrictParsing();

    config.AddBranch("ticket", t =>
    {
        t.SetDescription("Tickets: every repo's permanent ticket log, in the ticket database.");
        t.AddCommand<TicketNewCommand>("new").WithDescription("Add a ticket with the next free ID; prints the ID, and warns on stderr of open tickets in the repo whose summary reads alike (--template starts the description from the type's template).");
        t.AddCommand<TicketTemplateCommand>("template").WithDescription("Print a ticket type's description template (fix: symptom, cause, test; feature: story, acceptance); 'ticket new --template' starts from it.");
        t.AddCommand<TicketCloseCommand>("close").WithDescription("Move a ticket to closed (or wont-do).");
        t.AddCommand<TicketReopenCommand>("reopen").WithDescription("Move a closed or wont-do ticket back to open (--reason, recorded in its history); --with-parents reopens the parents its close rolled up. A ticket labelled 'continuous' is never rolled up by its children closing.");
        t.AddCommand<TicketListCommand>("list").WithDescription("List tickets across the workspace (or one repo).");
        t.AddCommand<TicketShowCommand>("show").WithDescription("One ticket: its row, links (prerequisites included) and history; --versions lists every version, --version N shows one.");
        t.AddCommand<TicketGraphCommand>("graph").WithDescription("A ticket's requires chains both ways as an indented tree: what it waits for and what waits for it, blockers marked (--json for the nodes).");
        t.AddCommand<TicketLinkCommand>("link").WithDescription("Link two tickets or stories: tickets ticket link A requires B (--remove to unlink).");
        t.AddCommand<TicketCorrectCommand>("correct").WithDescription("Correct a ticket's type to the standard vocabulary (--type) or reword its summary (--summary), with --reason; recorded in its history.");
        t.AddCommand<TicketSuggestLinksCommand>("suggest-links").WithDescription("Propose likely duplicate/related links between open tickets whose summaries read alike, for the author to accept; nothing is linked (M.TIX-T316).");
        t.AddCommand<TicketNamesCommand>("names").WithDescription("Propose a friendly name for every open ticket without one (--output FILE to review), then --apply FILE to write the confirmed ones (M.TIX-T313).");
        t.AddCommand<TicketDescribeCommand>("describe").WithDescription("Set (--text, --file) or --clear a ticket's markdown description, kept apart from its one-line summary; recorded in its history.");
        t.AddCommand<TicketWhyCommand>("why").WithDescription("Set or replace a ticket's why (who needs it, what it unlocks), the '## Why' section of its description: why <ID> \"...\"; with no text, print it (M.TIX-T548).");
        t.AddCommand<TicketReassignCommand>("reassign").WithDescription("Give a ticket a new ID; the old one is kept in its history and still resolves.");
        t.AddCommand<TicketVerifyCommand>("verify").WithDescription("Check a repo's tickets, links and versions are valid.");
        t.AddCommand<TicketQueueCommand>("queue").WithDescription("Open tickets in queue order, with approval and priority.");
        t.AddCommand<TicketApproveCommand>("approve").WithDescription("Approve open tickets for work (--undo puts them back to proposed; --cascade their open part-of subtree too); with no IDs, list what waits for approval.");
        t.AddCommand<TicketRejectCommand>("reject").WithDescription("Reject an open ticket: it closes wont-do with --reason as its ref.");
        t.AddCommand<TicketPriorityCommand>("priority").WithDescription("Set a ticket's queue priority (higher runs sooner); --cascade sets it on its open part-of descendants too.");
        t.AddCommand<TicketEstimateCommand>("estimate").WithDescription("Show, set (estimate <ID> 300k) or --clear a ticket's effort estimate in tokens; --seed estimates every open ticket without one from the Orchestrator's TicketCosts medians. Within a priority the queue runs the smallest first.");
        t.AddCommand<TicketBumpCommand>("bump").WithDescription("Raise (or with a negative --by, lower) a ticket's priority.");
        t.AddCommand<TicketAssignCommand>("assign").WithDescription("Assign a ticket to a member's login (assign <ID> <email>): it's dispatched only on that login; --unassign takes it off them, --redelegate hands it on like an unassigned ticket.");
        t.AddCommand<TicketDivvyCommand>("divvy").WithDescription("Split a repo's open tickets between members' logins (--member, repeatable) so they work it side by side: balanced by estimate, prerequisite chains kept together, tickets being worked left alone; --rebalance evens unstarted work for whoever ran dry, --dry-run previews.");
        t.AddCommand<TicketBlockCommand>("block").WithDescription("Make a ticket wait for others (--by X-T1, repeatable), or --clear it.");
        t.AddCommand<TicketReserveCommand>("reserve").WithDescription("Set aside tokens for a ticket so background work can't spend them first (0 releases).");
        t.AddCommand<TicketWorkingCommand>("working").WithDescription("Record the session working a ticket now (--login, --session) or --clear it; the Orchestrator writes it, Tickets Desktop links back.");
        t.AddCommand<TicketNoteCommand>("note").WithDescription("Append a comment to a ticket: tickets ticket note <ID> \"markdown\" [[--author X]] (- reads it from stdin). Notes are never changed or deleted.");
        t.AddBranch("label", l =>
        {
            l.SetDescription("Ticket labels and components (a component is a 'component:' label); 'tickets ticket list --label X' filters by them.");
            l.AddCommand<TicketLabelAddCommand>("add").WithDescription("Label a ticket: label add <ID> <LABEL>... (recorded in its history).");
            l.AddCommand<TicketLabelRemoveCommand>("remove").WithDescription("Take labels off a ticket: label remove <ID> <LABEL>...");
            l.AddCommand<TicketLabelListCommand>("list").WithDescription("A ticket's labels, or with no ID every label in use and how many tickets carry it.");
        });
        t.AddCommand<TicketLevelCommand>("level").WithDescription("Show a ticket's level, or set it: level <ID> epic|feature|story|task (replaces any other level: label).");
        t.AddCommand<TicketOrphansCommand>("orphans").WithDescription("Open tickets (epics aside) with no epic above them in their own repo (--repo, --json).");
        t.AddCommand<TicketSplitCommand>("split").WithDescription("Split a ticket into tasks: split <ID> --task \"summary\" (repeatable) or --file PATH (\"name | summary\" lines); each a level-task child part-of it, its type, approval and priority; --sequential chains requires, --name-prefix names them.");
        t.AddCommand<TicketHygieneCommand>("hygiene").WithDescription("Closed tickets that may not be done: no Ref cited, or a later ticket says it came back.");
        t.AddBranch("review", r =>
        {
            r.SetDescription("What looks finished, replaced or out of order among a repo's open tickets, by rule and with its evidence; --apply closes the clear ones and fills missing priorities, --judge proposes the doubtful ones to the owner (accept, decline).");
            r.AddCommand<TicketReviewCommand>(TicketReviewCommand.Name).WithDescription("The review itself, and what 'review' alone or with options runs (--repo, --apply, --max-close, --judge, --max-judge, --model, --dry-run, --quiet-hours, --stale-days, --json).");
            r.AddCommand<TicketReviewAcceptCommand>("accept").WithDescription("Do what the review proposed for a ticket: close it as wont-do with the reason, or give the feature and its tree the new rank.");
            r.AddCommand<TicketReviewDeclineCommand>("decline").WithDescription("Drop what the review proposed for a ticket; it isn't proposed again until the ticket changes.");
        });
        t.AddCommand<TicketStatsCommand>("stats").WithDescription("Ticket metrics from ticket_events: throughput and cycle time per period, and open tickets by repo and type over time (--by day|week|month, --periods N, --repo, --type, --json).");
        t.AddCommand<TicketIntakeCommand>("intake").WithDescription("File GitHub issues labelled orchestrator and CI failures on main as tickets (--dry-run to preview).");
    });

    config.AddBranch("milestone", m =>
    {
        m.SetDescription("Milestones: a checkable point on the way to a goal, across one or more repos, with acceptance checks; tickets and epics are part-of one (M.TIX-T335).");
        m.AddCommand<MilestoneNewCommand>("new").WithDescription("Add a planned milestone (--name, --goal, --repo repeatable, --order); prints its MS-n ID.");
        m.AddCommand<MilestoneListCommand>("list").WithDescription("Every milestone in order with its state, tickets done, growth since activation and checks passed (--state, --repo, --json).");
        m.AddCommand<MilestoneShowCommand>("show").WithDescription("One milestone: its goal, repos, member tickets with their status and a done/total count, its growth since activation, the additions waiting for approval, acceptance checks and history (--json).");
        m.AddCommand<MilestoneActivateCommand>("activate").WithDescription("Make a planned milestone active (or send one in acceptance back to active).");
        m.AddCommand<MilestonePlanCommand>("plan").WithDescription("Send an active milestone back to planned (--reason TEXT, kept in its history): its scope is no longer locked; refused for one that's planned, accepting, reached or dropped.");
        m.AddCommand<MilestoneAcceptCommand>("accept").WithDescription("Move an active milestone into acceptance; --reached accepts it as reached (--by WHO), refused while a check is fail or unknown unless --force.");
        m.AddCommand<MilestoneDropCommand>("drop").WithDescription("Drop a milestone that won't be reached (--reason); it stays on record.");
        m.AddCommand<MilestoneEditCommand>("edit").WithDescription("Change a milestone's --name, --goal, --order or --repo list.");
        m.AddCommand<MilestoneAddCommand>("add").WithDescription("Put tickets or epics on a milestone: milestone add <ID> <TICKET>... (each becomes part-of it; its children come with it). An active milestone's scope is locked: each waits for the owner's approval, unless --approved-by WHO.");
        m.AddCommand<MilestoneApproveCommand>("approve").WithDescription("The owner approves an addition waiting on an active milestone: milestone approve <ID> <ITEM> --by WHO; it becomes a member.");
        m.AddCommand<MilestoneDeclineCommand>("decline").WithDescription("The owner declines an addition waiting on an active milestone: milestone decline <ID> <ITEM> --by WHO [[--reason TEXT]]; it never joins.");
        m.AddCommand<MilestoneRemoveCommand>("remove").WithDescription("Take tickets or epics off a milestone: milestone remove <ID> <TICKET>...");
        m.AddBranch("check", c =>
        {
            c.SetDescription("A milestone's acceptance checks: evidence it's reached (a build, a file or package, a harness state, a sign-off). Stored here; the Orchestrator runs them.");
            c.AddCommand<MilestoneCheckAddCommand>("add").WithDescription("Add a check: check add <ID> --kind build|exists|harness|signoff --description TEXT [[--repo NAME]] [[--target TEXT]]; prints its number.");
            c.AddCommand<MilestoneCheckListCommand>("list").WithDescription("A milestone's checks and what each last came to (--json).");
            c.AddCommand<MilestoneCheckResultCommand>("result").WithDescription("Record a check's result: check result <ID> <N> pass|fail|unknown [[--evidence TEXT]].");
            c.AddCommand<MilestoneCheckRemoveCommand>("remove").WithDescription("Take a check off a milestone: check remove <ID> <N>.");
        });
    });

    config.AddBranch("filter", f =>
    {
        f.SetDescription("Saved filters: named ticket queries (repo: type: status: label: approval: and text) for 'ticket list --filter' and Tickets Desktop.");
        f.AddCommand<FilterListCommand>("list").WithDescription("Every saved filter and its query.");
        f.AddCommand<FilterSaveCommand>("save").WithDescription("Save (or replace) a named query: tickets filter save open-fixes \"type:fix status:open\".");
        f.AddCommand<FilterDeleteCommand>("delete").WithDescription("Delete a saved filter.");
    });

    config.AddBranch("db", d =>
    {
        d.SetDescription("The ticket database (MindAttic.Tickets/data/Tickets.db).");
        d.AddCommand<DbMigrateCommand>("migrate").WithDescription("Import every repo's USER_STORIES.md and verify each rebuilds byte-for-byte (--cutover then turns the files into generated views).");
        d.AddCommand<DbExportCommand>("export").WithDescription("A repo's USER_STORIES.md, rebuilt from the database.");
        d.AddCommand<DbCheckCommand>("check").WithDescription("Bad IDs, types, dates, dangling links and prerequisite cycles.");
        d.AddCommand<DbRenderCommand>("render").WithDescription("Rewrite each repo's generated USER_STORIES.md view from the database.");
        d.AddCommand<DbSyncCommand>("sync").WithDescription("Re-render every USER_STORIES.md view and refresh the local mirror from the server; commits nothing (M.TIX-T1044).");
        d.AddCommand<DbReconcileCommand>("reconcile").WithDescription("Rebuild the SQLite copy whole, check it against the server by row counts and checksums, then rebuild or reorganize fragmented indexes and update statistics (--dry-run reports only).");
        d.AddCommand<DbExportLegacyCommand>("export-legacy").WithDescription("Every repo's frozen stories, epics, backlog items, blocks and backlog links to data/legacy-planning.sql and a JSON copy, checked against the live tables' row counts.");
        d.AddCommand<DbSchemaCommand>("schema").IsHidden().WithDescription("setup-node.ps1's owner step (M.TIX-T739): --print writes the SQL Server schema's idempotent T-SQL; --check exits 2 when the schema is behind or this machine's login is db_owner, 3 when the database can't be reached.");
        d.AddBranch("server", s =>
        {
            s.SetDescription("Where the ticket database is kept: SQL Server (its own database beside Prose's) or data/Tickets.db, with each table's rows in both.");
            s.SetDefaultCommand<DbServerStatusCommand>();
            s.AddCommand<DbServerMigrateCommand>("migrate").WithDescription("Copy data/Tickets.db into SQL Server (--server, --database or --connection; the database is created), check every table's row count, then use it on this machine; --replace copies over a database that already holds tickets.");
            s.AddCommand<DbServerBackCommand>("back").WithDescription("Copy the SQL Server database back into data/Tickets.db and stop using SQL Server on this machine.");
        });
    });

    config.AddBranch("codes", c =>
    {
        c.SetDescription("Project codes that prefix ticket IDs.");
        c.AddCommand<CodesCheckCommand>("check").WithDescription("Workspace checks: duplicate codes, missing files, malformed tables.");
    });

    config.AddBranch("repos", r =>
    {
        r.SetDescription("Workspace-wide repo jobs.");
        r.AddCommand<ReposStatusCommand>("status").WithDescription("Local-only work and GitHub state for every repo.");
        r.AddCommand<ReposPruneCommand>("prune").WithDescription("Delete folders of archived / untagged repos that are safe to remove (preview unless --apply).");
        r.AddCommand<ReposRolloutTicketsCommand>("rollout").WithDescription("Give every repo a USER_STORIES.md with a ticket log (preview unless --apply).");
        r.AddCommand<ReposRenameCommand>("rename").WithDescription("Rename a repo's folder-name key everywhere the database keys it (backed up first; doesn't touch disk).");
        r.AddCommand<ReposRecodeCommand>("recode").WithDescription("Change a repo's project code, reassigning its ticket, story and epic IDs (old IDs still resolve; backed up first).");
        r.AddCommand<ReposRenamesCommand>("renames").WithDescription("List recorded repo renames (--repo to filter).");
    });

    config.AddCommand<LedgerCommand>("ledger").WithDescription("The comb (MAT-T484): write <REPO>/docs/CODE_LEDGER.md, every tracked source file and the seated ticket that accounts for it (assigned rows kept; --json prints the rows, --check exits 1 below 100%).");
    config.AddCommand<OrderCommand>("order").WithDescription("The build order (MAT-T484): every repo ranked simplest first (KLOC of tracked source + open leaves; Prose, Gadfly, Convergence, SpaceGod pinned last), written to <root>/docs/buildup/BUILD_ORDER.md and build-order.json (--out DIR writes elsewhere) (M.TIX-T553).");
    config.AddCommand<MembranesCommand>("membranes").WithDescription("Open features and epics of <REPO> with two or more parts and no 'membrane' child, the story that makes the parts work as one; --apply files a skeleton membrane for each (level:story, requires every open sibling) (M.TIX-T551).");
    config.AddBranch("membrane", m =>
    {
        m.SetDescription("A membrane's own checks (M.TIX-T669).");
        m.AddCommand<MembraneCrossreadCommand>("crossread").WithDescription("For a membrane joining documents (no build to run): follow <PAGE...>'s links to their headings and check every inline code span against real names in its repo's src tree, recording the combined report as a 'Crossread:' note on <ID>; exits 1 when anything didn't resolve.");
    });
    config.AddBranch("plan", p =>
    {
        p.SetDescription("Checks on a repo's plan before it is built up (MAT-T484).");
        p.AddCommand<PlanCheckCommand>("check").WithDescription("What <REPO>'s plan still lacks: stories without acceptance or a why, open containers with no parts, single-part epics, containers missing a membrane, a container whose children don't cover its acceptance clauses (M.TIX-T628), an open ticket whose only part-of parent is in another repo (M.TIX-T673), a code ledger below 100%; exits 1 when anything is found (--json) (M.TIX-T554).");
    });
    config.AddBranch("spec", s =>
    {
        s.SetDescription("Checks on a repo's docs/SPEC.md against its ticket tree (M.TIX-T535).");
        s.AddCommand<SpecCheckCommand>("check").WithDescription("How far <REPO>'s docs/SPEC.md '## 4.' section has drifted from the live tree, read leniently: a cited ID that doesn't resolve, a tree epic/feature/story (not wont-do) missing from it, a status that disagrees (built vs. open, or the wrong MS-n), a wont-do ticket still listed. Read-only: never writes the SPEC or the tree; exits 1 when anything is found (--json) (M.TIX-T535).");
    });
    config.AddCommand<ReasonCommand>("reason").WithDescription("Architecture pass on a container (an epic, feature, story or a milestone's MS-n id, M.TIX-T610): one model (through Legion) designs how its children fit from them, the whole subtree's existing requires links and its SPEC '## 6.' interfaces section (M.TIX-T636), its SPEC section (none for a milestone) and the ECOSYSTEM owner table, written to its description's '## Design' (a milestone's own design column, carrying only its Goal besides); an Owners line contradicting the owner table is flagged, not silently fixed (--dry-run prints it, --prompt-only shows the prompt) (M.TIX-T549).");
    config.AddCommand<GapsCommand>("gaps").WithDescription("Find the stories missing between a container's (or repo's) children: missing requires links (the whole subtree rolled up, M.TIX-T611, so a link its tasks already have isn't proposed again), the membrane that joins them, acceptance no child covers; the prompt also carries the subtree's existing requires links and the SPEC '## 6.' interfaces section (M.TIX-T636); --apply files the stories as proposed tickets, each with a 2-4 word name and one-line summary enforced (M.TIX-T613), for the owner to approve (M.TIX-T550).");
    config.AddCommand<ViewCommand>("view").WithDescription("Open a read-only page of every repo's stories and tickets in MindAttic.Browser.");
    config.AddCommand<ChangeCommand>("change").WithDescription("Change intake (M.TIX-T695): place the Visionary's mid-build <REQUEST> against docs/ECOSYSTEM.md's vision and the repo's SPEC and open tree (one model call through Legion), decompose it into leaves plus the membranes and links it creates, and show the container's build waves before and after. Dry run by default (the plan diff, cached); --apply files exactly that: fitting work approved, new scope proposed with a SPEC line, invalidated work reopened with its reason; a conflict files one interview question for the Visionary and no work.");
    config.AddCommand<AssembleCommand>("assemble").WithDescription("Gather a membrane's siblings' handoffs (what each built, its interfaces, where it lives, what the membrane needs to know) as the assembling CLI's context, from what the membrane itself requires (--json) (M.TIX-T626).");
    config.AddCommand<ScopeCommand>("scope").WithDescription("Bind tickets to one CLI agent: scope <AGENT> <ID>...; the queue and allocation ('ticket queue --agent') never hand that CLI anything outside its scope, and no other CLI closes a ticket inside it. --clear releases them (refused for one scoped to someone else, unless AGENT is left out); with no IDs, lists what's scoped (M.TIX-T625).");
});

MindAttic.Tickets.Cli.TicketsLog.Start("Cli");
var log = MindAttic.Tickets.Cli.TicketsLog.For("Command");
var line = "tickets " + string.Join(' ', args);
try
{
    var code = app.Run(TicketReviewCommand.RewriteArgv(TicketNoteCommand.RewriteStdinArgv(args)));
    log.Information("{Command:l} exited {Code}", line, code);
    MindAttic.Tickets.Data.TicketsTrace.Write($"exited {code}");
    return code;
}
catch (Exception ex) when (ex is CommandParseException or CommandRuntimeException)
{
    log.Warning("{Command:l}: {Message:l}", line, ex.Message);
    Spectre.Console.AnsiConsole.MarkupLine($"[red]{Spectre.Console.Markup.Escape(ex.Message)}[/]");
    return 2;
}
catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException or IOException or HttpRequestException
    or System.Data.Common.DbException or FormatException)
{
    log.Error(ex, "{Command:l} failed: {Message:l}", line, ex.Message);
    Spectre.Console.AnsiConsole.MarkupLine($"[red]error:[/] {Spectre.Console.Markup.Escape(ex.Message)}");
    return 1;
}
catch (Exception ex)
{
    log.Fatal(ex, "{Command:l} crashed", line);
    throw;
}
finally
{
    MindAttic.Tickets.Cli.TicketsLog.Stop();
}
