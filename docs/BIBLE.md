---
codex: 1
project: MindAttic.Tickets
code: M.TIX
layer: bible
status: living
updated: 2026-11-27
---

# MindAttic.Tickets — Project Bible
> Single source of truth for what MindAttic.Tickets IS, is NOT, and the rules that keep it coherent.
> README says how to build/run; this says how to think about the system.

## 1. The one sentence {#M.TIX-§1}
MindAttic.Tickets is the workspace's ticket engine and repo job runner: a .NET library plus a
`tickets` CLI that keeps every repo's milestones and permanent ticket log — each ticket placed in
a tree by level (`epic` → `feature` → `story` → `task`) and `part-of` links — in one database: a
SQL Server database, `MindAttic.Tickets` on mindattic-01, the store of record (`tickets db server
migrate`, M.TIX-T131), with `data/Tickets.db` kept a complete local SQLite mirror that is never
committed (M.TIX-T1044); SQLite alone (`data/Tickets.db` is then the store) on a machine with no
server configured. It also runs workspace-wide jobs (status, prune, rollout) safely across every
repo under `D:\Projects\MindAttic`.

## 2. The product promise {#M.TIX-§2}
- Every change and fix gets a ticket with a stable `CODE-T<n>` ID, kept forever in the repo it
  belongs to, so history travels with the code in git.
- One query answers "every open ticket", "what got fixed this week", across all repos.
- Rules are enforced by a tool, not remembered by an agent: next ID, vocabulary, append-only rows,
  table last, unique project codes.
- Workspace jobs are repeatable and safe: a preview first, nothing destructive without `--apply`
  and a typed `yes`, and nothing deleted that exists only on this machine unless explicitly
  overridden.

## 3. What it is NOT {#M.TIX-§3}
- NOT a hosted tracker. The store of record is the SQL Server database `MindAttic.Tickets` on
  mindattic-01 (the workspace's own server, `%APPDATA%\MindAttic\MindAttic.Tickets\database.json`;
  `tickets db server migrate`, M.TIX-T131), or `data/Tickets.db` (SQLite) alone on a machine with no
  server configured. On SQL Server, `data/Tickets.db` is kept a complete local mirror, brought up to
  date after every write, so there's never a copy that needs reconciling by hand.
- NOT a database in git. The repo holds no copy of the data (M.TIX-T1044): `data/Tickets.db` and the
  retired dump (`data/dump/`, `data/Tickets.sql`) are ignored, and `tickets db sync` commits nothing.
  Backups are MindAttic.Scheduler's: the server is backed up to `R:\Backups\Databases\` and
  restored from a `.bak` (see LAW-1).
- NOT an agent and NOT an LLM client. No code path calls an LLM SDK or API.
- NOT the Launcher. MindAttic.Launcher launches agent tabs and orchestrates; it calls this library
  as one front door ([HOUSE-LAW-6](../../MindAttic.HouseRules.md#HOUSE-LAW-6)). This repo owns
  tickets and workspace jobs.
- NOT a git client for commits. `/commit` commits; it calls `tickets ticket` to log the work.
- NOT a free-form document editor. A ticket's place in the plan is its level (`ticket level <ID>
  epic|feature|story|task`) and its `part-of` links (`ticket new --parent`, `ticket split`);
  milestones group ticket trees toward a goal (`milestone new`/`add`). Edited only through the
  CLI, which keeps the database and each generated view in step.

## 4. Architecture canon {#M.TIX-§4}
```
   tickets CLI (src/MindAttic.Tickets.Cli, Spectre.Console.Cli)      Launcher menu, /commit
                 |                                                         |
                 +-------------------- MindAttic.Tickets (library) -------+
                                   |                       |
                 Data/ (TicketsDb: SQL Server      Repos/ (git + GitHub)
                 or SQLite, M.TIX-T131)             RepoStatus, GitHubRepoIndex,
                 Log/ Ticket, levels, milestones     DependencyScan, PrunePlanner
                                   |                       |
   SQL Server database (store of record, when configured),  git -C <repo>, api.github.com
   data/Tickets.db (its local mirror, never committed, or the store itself),
   <repo>/docs/USER_STORIES.md (generated view, `tickets db render`)
```
### 4.1 Projects
- `src/MindAttic.Tickets` — the library (net10.0), packed to `C:\LocalNuGet`.
- `src/MindAttic.Tickets.Cli` — the `tickets` exe.
- `src/MindAttic.Tickets.Desktop` — Tickets Desktop, the WPF ticket app (net10.0-windows).
- `src/MindAttic.Tickets.Desktop.Core` — what Tickets Desktop runs on without WPF (net10.0): ticket store, settings, message bus, handoff, log, the dialog, clipboard, dispatcher and command-requery seams, and the view models, MainViewModel among them.
- `src/MindAttic.Tickets.UiHost` — Tickets Desktop's model without a window, for the Electron app (net10.0, MindAttic.Components.Electron.Host): publishes the queue summary, view, filters, selected ticket, status and zoom as state over a loopback socket found through `%LOCALAPPDATA%\MindAttic\Tickets\uihost.json`.
- `tests/MindAttic.Tickets.Tests` — NUnit 4.
- `tests/MindAttic.Tickets.Desktop.Tests` — NUnit 4: Tickets Desktop's view model and store.

### 4.2 Domain model (nouns)
- **Repo** — a git repo directly under the workspace root (`Workspace.cs`).
- **TicketsDb** — the database connection and schema: repos, tickets, their levels and labels,
  links, milestones and ticket history, on SQL Server or SQLite (`Data/TicketsDb.cs`,
  `Data/TicketsDb.Server.cs`, `Data/TicketsServer.cs`).
- **Ticket** — one row: ID, Date, Type, Status, Summary, Ref (`Log/Ticket.cs`).
- **Ticket level** — where a ticket sits in the planning tree, kept as its one `level:<x>` label
  (`epic` → `feature` → `story` → `task`) plus `part-of` links to its parent; an epic also carries
  the plain `epic` label (`Data/TicketsDb.Level.cs`, M.TIX-T362).
- **Milestone** — a checkable point on the way to a goal across one or more repos: a goal, repos,
  an order, a state (`planned` → `active` → `accepting` → `reached`, or `dropped`) and its own
  `MS-n` ID; tickets and epics join one with an ordinary `part-of` link (M.TIX-T335).
- **StoryDocument / StoryFile** — parses a repo's generated `docs/USER_STORIES.md` back into
  ordered blocks so `tickets db migrate` can import a workspace not yet in the database; stories,
  epics and backlog items are the legacy planning rows it reads, being retired in favor of the
  ticket tree (`Stories/StoryDocument.cs`, `Log/StoryFile.cs`).
- **RepoStatus** — what a repo holds only locally (`Repos/RepoStatus.cs`).
- **GitHubRepoInfo** — archived flag and topics for a repo (`Repos/GitHubRepoIndex.cs`).
- **PruneCandidate / PruneBlocker** — a repo that no longer belongs, and why it can't simply go
  (`Repos/PrunePlanner.cs`).

### 4.3 Key services (verbs)
- `TicketsDb.Add` / `Close` / `CorrectType` — append a ticket, move its status, or relabel a
  nonstandard type (one of the two sanctioned exceptions to append-only, recorded in `ticket_events`).
- `TicketsDb.RenameRepo` / `RepoRenames` — rename a repo's folder-name key everywhere it's used
  (repos, blocks, epics, stories, backlog_items, tickets.repo), backing up the database first; the
  other sanctioned exception. The old name is kept forever in `repo_renames`, and each moved ticket
  gets a 'repo' `ticket_events` row, so the repo and every ticket trace back to their original name;
  a stale `--repo <old name>` keeps resolving through that history.
- `TicketsDb.SetLevel` / `Orphans` — set a ticket's one `level:` label, and list open tickets with
  no epic ancestor in their own repo (M.TIX-T362, M.TIX-T389).
- `TicketsDb.Split` — break a ticket into `level:task` children `part-of` it, approved like the
  parent, optionally chained by `requires` (M.TIX-T363).
- `TicketsDb.Milestones` / `AddToMilestone` / `MilestoneChecks` / `MilestonesOf` — milestones,
  their member tickets and acceptance checks, and the scope-lock approval queue on an active one
  (M.TIX-T335, M.TIX-T347).
- `TicketsDb.AddLink` / `RemoveLink` / `Requires` — links between any two tickets or stories
  (`requires` is a prerequisite; a `requires` cycle is refused).
- `TicketsDb.Render` / `StaleViews` / `Export` — rewrite a repo's generated `docs/USER_STORIES.md`
  view from the database, or report which views have fallen out of date.
- `TicketsDb.Import` / `Check` / `Dump` — migrate a repo's file in (only used once per repo, by
  `db migrate`), validate the whole database, and produce a readable SQL dump on demand (no longer
  written to the repo, M.TIX-T1044).
- `TicketRules.Validate` / `CheckAppendOnly` — the same rules, still used by the markdown fallback
  and by `Check` on the database.
- `WorkspaceTickets.All` / `Check` / `DeriveCode` — cross-repo listing, checks, project codes
  (reads the database once migrated, a repo's file otherwise).
- `RepoStatus.Read` — uncommitted, unpushed, stashes, local-only ignored files.
- `GitHubRepoIndex.FetchAsync` / `WithRenamesAsync` — one sweep of `/user/repos`, plus redirects
  for renamed repos whose local `origin` predates the rename.
- `DependencyScan.Scan` — repos reaching into a sibling folder by relative path.
- `PrunePlanner.Plan` / `DeleteFolder` — candidates, blockers, safe deletion.

## 5. The Laws {#M.TIX-§5}
This project **inherits** the org-wide laws in
[`MindAttic.HouseRules.md`](../../MindAttic.HouseRules.md) by reference. The directly
load-bearing ones: [HOUSE-LAW-1](../../MindAttic.HouseRules.md#HOUSE-LAW-1) (whole-number
versions), [HOUSE-LAW-3](../../MindAttic.HouseRules.md#HOUSE-LAW-3) (the GitHub token comes from
Vault), [HOUSE-LAW-6](../../MindAttic.HouseRules.md#HOUSE-LAW-6) (one engine; CLI, Launcher and
`/commit` are front doors), [HOUSE-LAW-8](../../MindAttic.HouseRules.md#HOUSE-LAW-8) (every ✅
story cites a test).

### {#M.TIX-LAW-1} The ticket database is the only store.
Every repo's milestones, tickets (placed in a tree by level and `part-of` links) and the links
between them live in the ticket database and nowhere else (amended 2026-10-15 by M.TIX-T20;
markdown was the store before). The database is `data/Tickets.db` (SQLite) by default, or a local
SQL Server database once migrated (`tickets db server migrate`; amended 2026-10-22 by M.TIX-T131),
with `data/Tickets.db` then kept a complete copy, brought up to date after every write. A
repo's `docs/USER_STORIES.md` is a generated, read-only view (`tickets db render`); `db check` flags a hand edit.
Amended 2026-12-14 by M.TIX-T1044: the store of record is the SQL Server on mindattic-01, the repo
holds no copy (`data/Tickets.db` is a local, git-ignored mirror; the dump is retired), and the server
is backed up by MindAttic.Scheduler to `R:\Backups\Databases\`. To restore: put the latest
`MindAttic.Tickets` `.bak` back on the server (`RESTORE DATABASE [MindAttic.Tickets] FROM DISK = '<file>.bak'
WITH REPLACE`, as the server's owner), then run `tickets db reconcile` on each machine to rebuild its
mirror and check it against the server. With no usable `.bak`, a machine's mirror is a complete copy:
`tickets db server migrate --replace` copies it back into the server.

### {#M.TIX-LAW-2} Ticket rows are append-only.
A row is never deleted or reworded. The database enforces it with triggers: a ticket can't be deleted, and only
its status and ref can be updated; every change is recorded in `ticket_events`. Only Status (open → closed / wont-do) and Ref change,
with three sanctioned, logged exceptions that lift the trigger for one update: `CorrectType` (a nonstandard type),
`RenameRepo` (its `repo` key, when the repo's folder is renamed) and ID reassignment (`ticket reassign`, or
`repos recode` for a whole repo's code; amended 2026-10-20 by M.TIX-T121). A reassigned ID keeps its history: the old
ID is kept forever in the append-only `id_history` table and as an `id` entry in the ticket's own history, and every
lookup by it (`ticket show`, links, the commit-msg hook) still finds the ticket. IDs are
the highest existing number + 1 and are never reused, including former IDs. `ticket verify` fails if a committed row was
deleted or reworded.

### {#M.TIX-LAW-3} Nothing is lost.
Each repo's file was imported as ordered blocks as well as structured rows, and the migration only
cut a repo over after its file rebuilt from the database byte-for-byte (line endings and BOM included).

### {#M.TIX-LAW-4} Destructive jobs preview by default and never lose what only exists here.
`prune` and `rollout` change nothing without `--apply`; `prune --apply` also needs a typed `yes`.
A folder with uncommitted, unpushed or stashed work or local-only ignored files is blocked unless
named in `--override`. A repo with no GitHub copy, or one a kept repo depends on by path, can never
be overridden.

### {#M.TIX-LAW-5} Models only through Legion, only to plan.
No code path links an LLM SDK or calls a model provider directly. The plan-reasoning commands (`reason`, `gaps`,
`change`) may ask a model through MindAttic.Legion for advice, and only as a reviewed proposal: nothing is filed until a
dry run has been shown and applied. Every other path stays model-free (Visionary's answer to M.TIX-T709, 2026-12-01).

## 6. Verified state {#M.TIX-§6}
- `dotnet build MindAttic.Tickets.slnx`: 0 warnings, 0 errors.
- `dotnet test`: 147 passing NUnit tests (Tickets Desktop's tickets page and `--ticket` opening and handoff, database import/export/links/history, the ticket queue, repo rename,
  story/epic/backlog editing, the CLI commands through the real `tickets` on a temp workspace,
  ticket parsing and writing on the markdown fallback, rules, workspace checks, code derivation,
  git status on real temp repos, GitHub index with a fake handler, dependency scan, prune planning).
- First real run (2026-10-12): `ticket list` read 35 tickets across the workspace, `codes check`
  found the duplicate `GG` code, and `repos prune` blocked MindAttic.Telemetry because
  GridGameGaiden loads it from its folder, resolved MindAttic.Cryptography's pre-rename origin,
  then deleted 20 folders with the user's confirmation.
- Database cutover (2026-10-15, M.TIX-T20): 46 repos migrated, 1046 stories, 561 tickets, 831 links,
  every file rebuilt byte-for-byte before the cutover.

## 7. Active frontier {#M.TIX-§7}
See the Priority backlog in [USER_STORIES.md](USER_STORIES.md).

## 8. Quality bar {#M.TIX-§8}
A feature is done when it has a focused NUnit test, the solution builds with zero warnings, and
any command that writes or deletes has a preview path. Anything touching other repos is tried on
temp directories in tests before it runs on the real workspace.

## 9. Glossary {#M.TIX-§9}
- **Workspace root** — `D:\Projects\MindAttic`, the parent of every repo (`--root` overrides).
- **Ticket log** — a repo's tickets in the database, shown as the `## Tickets` table at the end of
  its generated `docs/USER_STORIES.md` view.
- **Level** — where a ticket sits in the planning tree: `epic`, `feature`, `story` or `task`, kept
  as its one `level:` label (`ticket level`).
- **Milestone** — a checkable point on the way to a goal across one or more repos, with its own
  `MS-n` ID (never a ticket ID); tickets and epics join one with a `part-of` link.
- **Project code** — the `code:` front-matter value that prefixes ticket IDs (`M.LNCH-T4`).
- **Local-only work** — anything a folder delete would lose: uncommitted, unpushed or stashed work,
  or ignored files that no build regenerates.
- **Candidate** — a repo whose GitHub copy is archived or lacks the `work-in-progress` topic.
- **Blocker** — a reason a candidate can't be deleted (local work, git error, no GitHub copy, a
  kept dependent).
