---
layer: port
status: living
ticket: M.TIX-T1054
---
# Electron port: callers, windows and ids

The caller inventory that section 6 of the Electron standard
(`MindAttic.Agency/docs/ELECTRON-STANDARD.md`) asks for. Taken on 2026-12-25 at MindAttic.Tickets `b123d32`.

Searched: the repos under `D:\Projects\MindAttic`, the shortcuts in `R:\Apps`, the Start menu, the desktop and the
pinned taskbar, the registered scheduled tasks, the per-user `Run` key and URL classes, Auto.GamePlay's TourGroup
and MindAttic.Scheduler's `jobs.json`. Not searched: `GunGreenEyes` and other machines.

The WPF exe is `MindAttic.Tickets.Desktop.exe` (`src/MindAttic.Tickets.Desktop`). The Electron exe is
`MindAttic.Tickets.Electron.exe`, with `resources\backend\MindAttic.Tickets.UiHost.exe` as its backend.

Each entry is **kept** (the UiHost, Core or the kit keeps it), **repointed** (a ticket changes the caller) or
**shimmed**. **Nothing is shimmed**, on the condition that the Orchestrator is repointed and redeployed on every
machine before the WPF exe is deleted: its builds name the exe. **Unsure** whether every mesh node will be; if one
will not, a `MindAttic.Components.Electron.Shim` forwarder is needed.

**Unsure** whether the WPF app is deleted at all: `M.TIX-T1055` deletes it after the parity sign-off, while
`docs/SPEC.md:257`-`317` and `M.TIX-T979` keep it installed. Both exes can ship side by side until that is settled.

## 1. Programs and files that name the exe

Lines in other repos are as found on 2026-12-25.

| Caller | Where | What it does | Mark |
|---|---|---|---|
| Orchestrator engine | `MindAttic.Orchestrator/src/MindAttic.SideBar.Core/OrchestratorOptions.cs:51` | `TicketsDesktopExe`: the deployed exe | Repointed: M.ORCH-T5710 |
| Orchestrator engine | `…/MindAttic.SideBar.Core/Tickets/TicketsDesktop.cs:70`-`95`, used by `Ui/Dashboard/DashboardCommands.cs:181`-`188` | starts it, or hands Electron Main the launch, with `--root`, `--ticket`, `--roadmap` | Repointed: M.ORCH-T5710 (switches unchanged) |
| Orchestrator window | `…/MindAttic.SideBar.Electron/src/shared/hostInstruction.ts:10`, `:25`; test `test/hostInstruction.test.ts:7` | `TICKETS_DESKTOP_EXE`: the only program Main will start for a ticket | Repointed: M.ORCH-T5710, together with the engine |
| Auto.GamePlay TourGroup | `Auto.GamePlay/tours/mindattic.tourgroup.json:801`-`825` | entry `MindAttic.Tickets` starts the exe | Repointed: AUTO-T153 |
| MindAttic.Showcase | `MindAttic.Showcase/catalog.json:36`; read by `server.js:53`-`62` and `media/record.py` | names the exe it shows and records | Repointed: proposed chore "catalog.json's MindAttic.Tickets exe becomes `MindAttic.Tickets.Electron.exe` once M.TIX-T973 deploys it". **Not filed:** MindAttic.Showcase is not in the ticket database |
| This repo's run menu | `run.ps1:45`, `:49`-`50` | `Exe`, the publish project and the manifest PostBuild | Repointed: M.TIX-T974 |
| Start menu `MindAttic\MindAttic Tickets.lnk` (and a Desktop one if present) | written by `run.ps1` PostBuild | opens `R:\Apps\MindAttic.Tickets\MindAttic.Tickets.Desktop.exe` | Repointed: M.TIX-T979 |
| `R:\Apps\MindAttic Apps\MindAttic.Tickets.lnk` | built by `MindAttic.Agency/shared/refresh-shortcuts.ps1` | the same exe | Repointed: follows `run.ps1`'s `Exe` (M.TIX-T979) |
| Tests that read the WPF sources | `tests/MindAttic.Tickets.Desktop.Tests/`: `LampDesktopSettingsTests.cs:268`, `StatsViewTests.cs:98`, `AccessibilityContrastTests.cs:40`, `AutomationNameTests.cs:43`-`44` | read `MainWindow.xaml` and `Theme/` | Repointed: M.TIX-T1055. The same project also tests Core view models, which should outlive WPF |
| Docs | `docs/overview.md:55`-`70`, `:218`, `docs/RELEASE.md:30`, `docs/BIBLE.md:71`, `docs/SPEC.md:317` | name the WPF app or exe | Repointed: M.TIX-T979 and M.TIX-T1055 |

These name the app but do not start its exe, so nothing changes (**kept**): comments in
`MindAttic.Media.Viewer/src/MindAttic.Media.Viewer.Core/Bus/AppBusClient.cs:77`,
`MindAttic.MessageBus/MindAttic.MessageBus.Contracts/Protos/tix.proto:40` and
`MindAttic.Components/dotnet/src/MindAttic.Components.Wpf/Theme.xaml:2348`; the title in
`mindattic.com/projects/projects.json:402`. The scheduled tasks `Tickets.Reconcile`
(`MindAttic.Scheduler/jobs.json:299`-`302`) and `Tickets\owner-unblock-digest` run the `tickets` CLI, which is not
part of the port.

## 2. Switches

| Switch | Where | Caller | Mark |
|---|---|---|---|
| `--root DIR` | `App.xaml.cs:38` | Orchestrator | Kept: the UiHost reads it (`UiHost/Program.cs:19`); Electron's `launch` mapping passes it on (M.TIX-T965) |
| `--ticket ID`, `--ticket=ID` | `Core/TicketHandoff.cs:22` | Orchestrator; `run.ps1` example | Kept: `launch` mapping on first and second start (M.TIX-T965) |
| `--roadmap [REPO\|ID]`, `--roadmap=…` | `Core/TicketHandoff.cs:45` | Orchestrator | Kept: `launch` mapping (M.TIX-T965, window in M.TIX-T957) |
| `--high-contrast` | `App.xaml.cs:40` | no program; a manual check | **Unsure:** Chromium follows Windows forced colours, but nothing forces them |
| `--write-settings-manifest` | `Program.cs:19` | `run.ps1:50` | Kept: moves to the UiHost, which does **not** handle it yet. `run.ps1` moves with M.TIX-T974; **unsure** which task adds the switch |
| `--tour` (new) | none in WPF | TourGroup | Kept: the kit's tour mode. It must show safe demo state (standard section 5) |

## 3. Pipes, mutexes, protocol, app bus

| Name | Where | Who else uses it | Mark |
|---|---|---|---|
| Pipe `MindAttic.Tickets.Desktop.<session id>` | `Core/TicketHandoff.cs:16` | only the app's own second start | Kept by the kit's single-instance lock, which hands over argv |
| Mutex `Local\MindAttic.Tickets.Desktop` | `Program.cs:13`, `:25` | only the app itself | Kept by the kit's single-instance lock |
| App-bus source name `tickets-desktop` | `Core/Bus/AppBus.cs:34` | Orchestrator: `Status/AppBus.cs:99`, `Health/LinkProbe.cs:54` | Kept: same name (M.TIX-T970) |
| App-bus presence handling `open-ticket` | `Core/Bus/AppBusClient.cs:198` | the dashboard sends it tickets | Kept (M.TIX-T970). The UiHost is silent today (`announce: false`, `UiHost/Program.cs:37`); the pid announced must be one whose window can come forward |
| App-bus `show-worker` request | `Core/Bus/AppBusClient.cs:207` | answered by the dashboard | Kept: Core (M.TIX-T970) |
| Daemon pipes `mindattic-orchestrator-status-<user>` and `…-status-in-<user>` | `Core/Bus/AppBus.cs:37`, `:40` | owned by the Orchestrator | Kept: Core, as a client |
| URL protocol | none registered (no `x://`, no `tickets://`) | none | The kit's `tickets` deep-link scheme is new; no caller to keep |

## 4. Other names something outside the process relies on

| Name | Where | Mark |
|---|---|---|
| Vault settings app id `Tickets` (also what **Settings…** opens) | `Core/Data/DesktopSettings.cs:18` | Kept: Core |
| UiHost discovery file `%LOCALAPPDATA%\MindAttic\Tickets\uihost.json` | `UiHost/Program.cs:29` | Kept: UiHost |
| MindAttic.Log application `MindAttic.Tickets` | `Core/TicketsLog.cs:16` | Kept: Core |
| `MINDATTIC_ORCHESTRATOR_EXE`, and the outbound `--show` and `--start` | `Core/OrchestratorLink.cs:16`, `:41`, `:45` | Kept: Core |
| `MINDATTIC_ORCHESTRATOR_DB` | `Core/Data/OrchestratorState.cs:109` | Kept: Core |
| `MINDATTIC_TICKETS_AUTHOR` | `Core/Data/TicketStore.cs:430` | Kept: Core |
| `tickets db sync --root` (the app starts the CLI) | `Core/Data/TicketStore.cs:704`-`706` | Kept: Core |

## 5. Windows and views

| Window | XAML lines | Size / minimum | Mark |
|---|---|---|---|
| `MainWindow`, title `MindAttic Tickets`, centred | 1615 | 1360 x 880 / 720 x 480 | M.TIX-T919 to M.TIX-T963 |
| `RoadmapWindow`, title `Roadmap · Tickets`, one at a time, owned by the main window | 139 | 1600 x 1000 / 560 x 360 | its own Electron window: M.TIX-T957 |
| `CommandPaletteWindow` | 70 | 640 x 460 / 360 x 220 | M.TIX-T961 |
| `NewTicketWindow` | 47 | 600 wide, height to content | M.TIX-T939 |
| `PromptModal` | 34 | dialog 520 wide | M.TIX-T939 |
| `App.xaml`, `Theme/Colors.xaml`, `Theme/Styles.xaml` (not views) | 15, 36, 358 | - | go with M.TIX-T1055; the kit's tokens replace them |

For `createApp({ window })`: `width: 1360, height: 880, minWidth: 720, minHeight: 480`; `title: "MindAttic Tickets"`.

`MainWindow` has nine views in one switcher (`Core/ViewModels/MainViewModel.cs:89`): Repos, Queue, Audit, Board,
Activity, Stats, Stories, Graph and Milestones. Beside them are the ticket detail pane, the story editor, the
milestone pane and two toast hosts. The other dialogs are message boxes (help, confirmations) and the export file
picker.

The keyboard map is in `MainWindow.xaml:14`-`41`, plus Ctrl+Shift+M for the Roadmap (`App.xaml.cs:50`) and the
list, board and detail key handlers in `MainWindow.xaml.cs` (M.TIX-T968).

## 6. `x:Name` and `AutomationId`

No `AutomationProperties.AutomationId` is set anywhere, so a WPF element's AutomationId is its `x:Name`.

### Named by the TourGroup entry (`tourgroup.json:809`-`824`): kept

| Stop | WPF element | Electron |
|---|---|---|
| `SearchBox=tour`, `SearchBox=` | `MainWindow.xaml:314` | DOM id `SearchBox` |
| `GraphFocusBox=AUTO-T88` | `MainWindow.xaml:846` | DOM id `GraphFocusBox` |
| `GraphHopsBox>2` | `MainWindow.xaml:851` | DOM id `GraphHopsBox`, with an option `2` |
| `StatsByBox>Month` | `MainWindow.xaml:920` | DOM id `StatsByBox`, with an option `Month` |
| `Queue`, `Repos`, `Board`, `Graph`, `Stories`, `Milestones`, `Stats`, `Activity` | items of `ViewChoice` (`:308`) | accessible name equal to the view's name |
| `Links as a list` | the Graph view's expander (`:861`) | accessible name `Links as a list` |

### Named by no tour, test or doc found

These are WPF internals; the port need not keep them as DOM ids.

- `MainWindow.xaml`: `ViewChoice`, `QueryBox`, `SavedFilterBox`, `RepoBox`, `TypeBox`, `ApprovalBox`, `WorkBox`,
  `LabelBox`, `StatusBox`, `SortBox`, `QueueList`, `TicketList`, `ActivityList`, `StoryList`, `MilestoneList`,
  `GraphKindBox`, `DetailPane`, `DetailTitle`, `StoryEditorPane`, `StoryTitle`, `StoryStatus`, `StoryStatement`,
  `StoryAcceptance`, `StoryEvidence`, `MilestonePane`, `MilestoneTitle`, `Announcer`.
- `NewTicketWindow.xaml`: `Repo`, `Type`, `Summary`, `Duplicates`, `Ref`, `Description`, `Error`.
- `PromptModal.xaml`: `Message`, `ChoicePanel`, `ChoiceLabel`, `Choice`, `TextPanel`, `TextLabel`, `Answer`,
  `Error`, `OkButton`.
- `CommandPaletteWindow.xaml`: `QueryBox`, `SummaryText`, `Announcer`, `ResultList`, `Bd`.
- `RoadmapWindow.xaml`: `Body`, `OpenColumns`.

The accessible names (`AutomationProperties.Name`) on controls are what screen readers hear; the parity check
(M.TIX-T975) should keep them.
