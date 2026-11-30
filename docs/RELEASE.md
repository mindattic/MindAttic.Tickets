---
layer: release
status: living
---
# MindAttic.Tickets — Release charter

> The one finish line this repo is working toward. Every open ticket in this repo sits under one of the epics
> below, and every epic is part of the milestone. Work that does not fit is out of scope until this milestone is
> reached (owner, 2026-11-27, MAT-T319).

## 1. What this is
The workspace's ticket engine: a .NET library, the `tickets` CLI and the Tickets Desktop WPF app that hold every
repo's tickets, links, milestones and history in one store (local SQL Server, with the committed `data/Tickets.db`
copy) and run workspace-wide repo jobs.

## 2. The milestone: MindAttic.Tickets 7.0, the planning tree {#milestone}
- **Milestone:** MS-15, "MindAttic.Tickets 7.0: the planning tree"
- **Published means:** an internal tool. Tickets Desktop 7.0.0 in `R:\MindAttic\Apps\MindAttic.Tickets\Debug` and
  `\Release`, and the `tickets` CLI 7.0.0 reinstalled from it.
- **The natural stopping point:** the ticket tree (milestone > epic > feature > story > task, built from part-of
  links and level labels) is the only planning model. The legacy stories/epics/backlog tables are archived and
  dropped. Tickets Desktop shows that tree, refreshes by delta instead of reloading 5,500+ tickets on every change,
  and takes its dialogs and toasts from MindAttic.Components.Wpf. With that, the tool matches how the portfolio is
  now planned, and nothing else is needed to run it.

## 3. Done when (acceptance checks)
Each line is also a `tickets milestone check` on MS-15.
1. build — `MindAttic.Tickets.slnx` builds clean (0 warnings) on main.
2. exists — the 7.0.0 Tickets Desktop exe is deployed at
   `R:\MindAttic\Apps\MindAttic.Tickets\Release\MindAttic.Tickets.Desktop.exe`.
3. signoff — the owner opens Tickets Desktop, sees MS-15's tree with rollups, closes a task and sees only that row
   refresh; the legacy story tables are gone, with their archive in `data/`.

## 4. Epics, in priority order
| Priority | Epic (ticket) | What it delivers | Features |
|---|---|---|---|
| 900 | M.TIX-T390 The ticket tree is the only plan | The legacy planning tables are archived and gone | M.TIX-T394 Freeze legacy writes (990), M.TIX-T395 Legacy tables archived and dropped (980) |
| 800 | M.TIX-T391 The plan is visible in Desktop | Milestone > epic > feature > task in Tickets Desktop, with rollups and execution order | M.TIX-T396 Milestone tree view (890), M.TIX-T397 Execution order (880) |
| 700 | M.TIX-T392 Desktop matches the family | Delta refresh, and the shared family dialogs and toasts | M.TIX-T235 Incremental refresh (790), M.TIX-T398 Shared family controls (780) |
| 600 | M.TIX-T393 Tickets 7.0 released | The closing epic: integration, hardening, reported defects closed, then polished and deployed | M.TIX-T399 Workspace integration (690), M.TIX-T400 Hardening and docs (680), M.TIX-T502 Reported defects closed (660), M.TIX-T401 Polish and release 7.0 (670) |

Open tasks (2026-11-30): T404 (drop tables); T405 tree view, then T188 epic filter; T178, T180 (MaModal dialogs);
T385 (delete the old C:\Apps deploy); T421, T419, T418, T417 (main green and known bugs). Done since the reset: T176,
T177, T179, T181, T186, T195, T337, T369-T371, T381, T402, T403, T406, T407.

The complete product, including what was built before this milestone and the finishing milestone after it (MS-92,
Tickets 8.0), is in [SPEC.md](SPEC.md).

## 5. Out of scope (not before this milestone)
The permanent exclusions (polish umbrella T175, story renumbering T170, client-machine writes T323, Repos tab extras
T376, a web shell) now live in SPEC.md §2.2, Never in the product. Deferred to MS-92: `tickets db restore` from the
dump and a viewer that shows links and history.

## 6. Current verified state
- The CLI covers tickets, links, history, levels (`ticket level`, `new --parent/--level`), `split`, parent
  roll-up close, `--unplanned`/`--containers` filters and milestones with scope lock and checks (M.TIX-T335,
  T347, T362-T366).
- Tickets Desktop has a Milestones view (Ctrl+9, M.TIX-T336), a Graph view, a command palette and a Stats view.
- The SQL Server store with change-tracked file copy (M.TIX-T342, T344) and the paused-serverless retry
  (M.TIX-T374, 6.0.1).
- run.ps1 uses the shared deploy-lib run menu; Debug and Release are deployed to `R:\MindAttic\Apps\MindAttic.Tickets`
  (e41bbec, 2026-11-26).
- `tickets ticket verify --repo MindAttic.Tickets`: OK.

## 7. Decision record
- 2026-11-27: charter drafted from README, BIBLE, git log and the open tickets (M.TIX-T386). Legion vote:
  **Approve**, 9 of 9 voters, plurality quorum reached, consensus 1.0; no dissent.
- Triage: 61 open before (including the job ticket and three MAT-T321 tooling tickets left alone) → done 2
  (T269, T384), duplicate 0, wont-do 39 (T170 and its 2 children, T175 and its 33 polish children, T323, T376), kept
  15 existing tasks plus T235 recast as a feature, and 6 new tasks (T402-T407) under 4 epics and 8 new features.
- 2026-11-30 - MAT-T360 consolidation: 74 open before -> done 2 (T177, T179), superseded 1 (T420 by T404), wont-do 53
  (T475 nothing to change; T422-T473 duplicates of T421), kept 18 (T417-T419, T421 recast under the new feature
  M.TIX-T502); spec: built 65 stories and tasks under closed epics T503-T523, MS-15 10 tasks, MS-92 3 stories (T524-T530).
- 2026-11-30 — MAT-T462 source-to-sea pass (MAT-T463): epics renamed to outcomes; M.TIX-T393 is the closing "Tickets 7.0 released" epic; MS-92 gains F11.4 Build waves from the plan (M.TIX-T531).
