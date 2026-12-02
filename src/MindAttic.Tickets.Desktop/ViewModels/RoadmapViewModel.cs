using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MindAttic.Components.Wpf.Mvvm;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>
/// One row of a Roadmap column (M.TIX-T541, from the Orchestrator's M.ORCH-T2394): a repo in the repo column
/// (<see cref="Depth"/> 0), or a ticket in the column that lists its parent's children, with its name, id, level and what it
/// holds, its description, its fill and who has it.
/// </summary>
public sealed class RoadmapRowViewModel : ObservableObject
{
    /// <summary>The height of one description line, so the description stops after the setting's line count.</summary>
    public const double DescriptionLineHeight = 18;

    private bool isSelected;

    internal RoadmapRowViewModel(RoadmapRepo repo)
    {
        Repo = repo;
        Id = repo.Repo;
        Name = repo.Repo;
        Meta = repo.Milestone ?? "No active milestone";
        Fraction = repo.Fraction;
        Detail = string.Join(" · ", new[]
        {
            repo.ChecksTotal > 0 ? $"checks {repo.ChecksPassed}/{repo.ChecksTotal}" : null,
            Count(repo.OpenTasks, "open task"),
            Count(repo.Epics.Count, "epic"),
        }.OfType<string>());
        Fill = Brush(Fraction >= 1 ? "MaGood" : Fraction > 0 ? "MaAccent" : "MaMuted");
    }

    internal RoadmapRowViewModel(int depth, RoadmapNode node, int descriptionLines)
    {
        Depth = depth;
        Node = node;
        Id = node.Id;
        Name = node.Name;
        var holds = node.Children.Count == 0 ? node.Status == TicketRules.Open ? null : node.Status
            : node.Children.Select(c => c.Level).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                ? Count(node.Children.Count, node.Children[0].Level)
                : Count(node.Children.Count, "child", "children");
        Meta = string.Join(" · ", new[] { node.Id, node.Level, holds }.OfType<string>());
        var text = PlainText(node.Description);
        Description = text.Length > 0 ? text : node.Summary == node.Name ? "" : node.Summary;
        DescriptionMaxHeight = Math.Max(0, descriptionLines) * DescriptionLineHeight;
        Fraction = node.Fraction;
        if (node.Who is { } who)
        {
            WhoName = who;
            Initials = InitialsOf(who);
        }
        Fill = Brush(Fraction >= 1 ? "MaGood" : node.WorkingLogin is not null || Fraction > 0 ? "MaAccent" : "MaMuted");
    }

    /// <summary>Which column it's in: 0 the repos, then 1 for a repo's top-level tickets, and one more per level down.</summary>
    public int Depth { get; }
    /// <summary>The repo's name, or the ticket's id.</summary>
    public string Id { get; }
    public string Name { get; }
    /// <summary>The repo's milestone, or the ticket's id, level and what it holds: "M.TIX-T396 · feature · 4 stories".</summary>
    public string Meta { get; }
    /// <summary>The ticket's description as plain text, else its summary when that isn't its name; empty for a repo.</summary>
    public string Description { get; } = "";
    public bool HasDescription => Description.Length > 0 && DescriptionMaxHeight > 0;
    public double DescriptionMaxHeight { get; }
    public double Fraction { get; }
    public double Percent => Math.Round(Fraction * 100);
    public string PercentText => $"{Percent:0}%";
    /// <summary>A repo's checks, open tasks and epics; empty for a ticket.</summary>
    public string Detail { get; } = "";
    public bool HasDetail => Detail.Length > 0;
    /// <summary>Done (MaGood), being worked or partly done (MaAccent), or not started (MaMuted).</summary>
    public Brush? Fill { get; }
    /// <summary>Whoever is working on the ticket, else whoever it's assigned to; null for nobody.</summary>
    public string? WhoName { get; }
    public string Initials { get; } = "";
    public bool HasWho => WhoName is not null;
    public RoadmapNode? Node { get; }
    public RoadmapRepo? Repo { get; }
    public string SpokenName => $"{Name}, {Meta}, {PercentText} done" + (WhoName is { } w ? $", {w}" : "");

    /// <summary>Whether it's the opened row of its column, whose children are the next column.</summary>
    public bool IsSelected { get => isSelected; internal set => Set(ref isSelected, value); }

    private static string Count(int n, string one, string? many = null) => $"{n} {(n == 1 ? one : many ?? one + "s")}";

    private static Brush? Brush(string key) => Application.Current?.TryFindResource(key) as Brush;

    /// <summary>Markdown as plain text, lightly: headings, quotes, list bullets, emphasis, code marks and link targets go, blank
    /// lines collapse.</summary>
    internal static string PlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var lines = new List<string>();
        foreach (var raw in markdown.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```") || line.All(c => c is '-' or '=' or '*' or '_' or '|' or ':' or ' ') && line.Length > 2) continue;
            line = Regex.Replace(line, @"^(#{1,6}\s+|>\s*|[-*+]\s+\[[ xX]\]\s+|[-*+]\s+)", "");
            line = Regex.Replace(line, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"(\*\*|__|`)", "");
            if (line.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0)) continue;
            lines.Add(line);
        }
        return string.Join("\n", lines).Trim();
    }

    internal static string InitialsOf(string name)
    {
        var at = name.IndexOf('@');
        var words = (at > 0 ? name[..at] : name).Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length switch
        {
            0 => "?",
            1 => words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant(),
            _ => $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[^1][0])}",
        };
    }
}

/// <summary>One column right of the repos: the children of the row opened in the column before it, under a header naming
/// them and their parent ("Features of M.TIX-T391 · The plan is visible in Desktop").</summary>
public sealed record RoadmapColumnViewModel(string Title, int Depth, IReadOnlyList<RoadmapRowViewModel> Rows);

/// <summary>One choice in the Assign to… picker (M.TIX-T733): a known login, how to show it, and how many open tasks across
/// every repo are already theirs.</summary>
public sealed record AssigneeOption(string Email, string DisplayName, int OpenTasks)
{
    public string Text => $"{DisplayName} ({(OpenTasks == 1 ? "1 task" : $"{OpenTasks} tasks")})";
}

/// <summary>One breadcrumb: a name and how deep it is (0 the repo, -1 all repos). A chevron leads every one but the first; the
/// last is where you are, shown as text rather than a button.</summary>
public sealed record RoadmapCrumb(string Name, int Depth, bool IsFirst, bool IsLast = false)
{
    public bool IsLink => !IsLast;
    public bool HasChevron => !IsFirst;
}

/// <summary>
/// The Roadmap (M.TIX-T541): every repo's open work as a tree of epics, features, stories and tasks with how far along each
/// is, read by the library's <see cref="RoadmapSource"/> off the UI thread. Drill-down columns: the repos, then one column per
/// opened row listing its children, as deep as the tree goes.
/// </summary>
public sealed class RoadmapViewModel(string workspaceRoot, DesktopSettings settings) : ObservableObject
{
    public const string PortfolioSort = "Portfolio order";
    public const string LeastDoneSort = "Least done";
    public const string MostOpenSort = "Most open tasks";

    private readonly RoadmapSource source = new();
    private readonly OrchestratorState orchestratorState = OrchestratorState.For(workspaceRoot);
    private RoadmapTree tree = RoadmapTree.Empty;
    private bool reading, readAgain;
    private string filter = "";
    private string sort = PortfolioSort;
    private List<string> path = [.. settings.RoadmapSelection];
    private (string? Repo, string? Id)? pendingOpen;
    private IReadOnlyList<RoadmapRowViewModel> repos = [];
    private IReadOnlyList<RoadmapColumnViewModel> columns = [];
    private IReadOnlyList<RoadmapCrumb> crumbs = [];
    private string status = "Reading the roadmap…";
    private string notice = "";
    private ICommand? selectCommand, crumbCommand, refreshCommand;

    /// <summary>The tree as last read.</summary>
    public RoadmapTree Tree
    {
        get => tree;
        private set { tree = value; Raise(); Raise(nameof(SummaryText)); Rebuild(); }
    }

    /// <summary>The heading's trailing text: "42% · 17 milestones".</summary>
    public string SummaryText
    {
        get
        {
            var percent = Math.Round(tree.Fraction * 100);
            return $"{percent:0}% · {tree.ActiveMilestones} milestone{(tree.ActiveMilestones == 1 ? "" : "s")}";
        }
    }

    /// <summary>What the last read said when it couldn't show the tree; empty once it has.</summary>
    public string Status { get => status; private set => Set(ref status, value); }

    /// <summary>The ticket database the window watches to read itself again when tickets change (M.TIX-T615).</summary>
    public string DbPath => TicketsDb.DefaultPath(workspaceRoot);

    /// <summary>How long tickets must stop changing before the open window reads itself again, and how often it does anyway.</summary>
    public TimeSpan RefreshDebounce => TimeSpan.FromMilliseconds(settings.RoadmapRefreshDebounceMs);
    public TimeSpan RefreshPoll => TimeSpan.FromSeconds(settings.RoadmapRefreshPollSeconds);

    /// <summary>The width of each column, the repos' too.</summary>
    public double ColumnWidth => settings.RoadmapColumnWidthPx;

    /// <summary>What the repo column is narrowed to: repos whose name or milestone holds it.</summary>
    public string Filter { get => filter; set { if (Set(ref filter, value ?? "")) Rebuild(); } }

    public IReadOnlyList<string> Sorts { get; } = [PortfolioSort, LeastDoneSort, MostOpenSort];
    public string Sort { get => sort; set { if (Set(ref sort, value ?? PortfolioSort)) Rebuild(); } }

    public IReadOnlyList<RoadmapRowViewModel> Repos { get => repos; private set => Set(ref repos, value); }
    /// <summary>The columns right of the repos, one per opened row.</summary>
    public IReadOnlyList<RoadmapColumnViewModel> Columns { get => columns; private set => Set(ref columns, value); }
    public IReadOnlyList<RoadmapCrumb> Crumbs { get => crumbs; private set => Set(ref crumbs, value); }

    /// <summary>The selection as repo then ticket ids, top down.</summary>
    public IReadOnlyList<string> SelectedPath => path;

    /// <summary>A row's click: opens it, its children the next column and any deeper column closed.</summary>
    public ICommand SelectCommand => selectCommand ??= new RelayCommand(p =>
    {
        if (p is not RoadmapRowViewModel row) return;
        Go([.. path.Take(row.Depth), row.Id]);
    });

    /// <summary>A breadcrumb's click: back up to that level.</summary>
    public ICommand CrumbCommand => crumbCommand ??= new RelayCommand(p =>
    {
        if (p is RoadmapCrumb crumb) Go([.. path.Take(crumb.Depth + 1)]);
    });

    public ICommand RefreshCommand => refreshCommand ??= new RelayCommand(Load);

    /// <summary>The selection moved by a click: the page scrolls the newest column into view.</summary>
    public event Action? Drilled;

    /// <summary>Opens the roadmap at <paramref name="repo"/>, or at the ticket <paramref name="id"/> with every column down to
    /// it; done once the tree is read when it hasn't been yet.</summary>
    public void Open(string? repo, string? id)
    {
        if (ReferenceEquals(tree, RoadmapTree.Empty)) { pendingOpen = (repo, id); return; }
        if (tree.PathTo(repo, id) is { } found) Go([.. found]);
        else Status = $"{id ?? repo} isn't on the roadmap.";
    }

    /// <summary>Reads the tree off the UI thread, then shows it; a read asked for while one runs follows it.</summary>
    public void Load()
    {
        if (reading) { readAgain = true; return; }
        if (SynchronizationContext.Current is null) return;
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        var (days, credit) = (settings.RoadmapClosedEpicDays, settings.RoadmapWorkingCredit);
        reading = true;
        Task.Run(() => source.Read(workspaceRoot, days, credit, DateTime.UtcNow)).ContinueWith(read =>
        {
            reading = false;
            if (read.Exception is { } ex)
            {
                TicketsLog.For("Roadmap").Warning(ex.GetBaseException(), "Couldn't read the roadmap");
                Status = $"Couldn't read the roadmap: {ex.GetBaseException().Message}";
            }
            else
            {
                Status = read.Result.Repos.Count == 0 ? "Nothing is open." : notice;
                notice = "";
                Tree = read.Result;
                if (pendingOpen is { } open) { pendingOpen = null; Open(open.Repo, open.Id); }
            }
            if (readAgain) { readAgain = false; Load(); }
        }, CancellationToken.None, TaskContinuationOptions.None, ui);
    }

    /// <summary>The workspace's known logins, each with how many open tasks across every repo on the roadmap are already
    /// theirs (M.TIX-T733): the Assign to… picker's valid values, so a bad or misspelled email can no longer be assigned.
    /// Most loaded first.</summary>
    public IReadOnlyList<AssigneeOption> Assignees()
    {
        var counts = tree.OpenTasksByAssignee();
        return [.. orchestratorState.Members()
            .Select(m => new AssigneeOption(m.Email, m.DisplayName, counts.GetValueOrDefault(m.Email)))
            .OrderByDescending(a => a.OpenTasks).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Assigns a row's ticket and every open ticket under it to <paramref name="email"/> (null: unassigns them), off the
    /// UI thread, as <see cref="TicketsDb.AssignBranch"/> does; the tree is read again after it, and what failed is said.</summary>
    public void AssignBranch(RoadmapRowViewModel row, string? email)
    {
        if (row.Node is not { } node || node.OpenBranch().Count == 0 || SynchronizationContext.Current is null) return;
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        Task.Run(() =>
        {
            using var db = TicketsDb.Open(TicketsDb.DefaultPath(workspaceRoot));
            return db.AssignBranch(node, email);
        }).ContinueWith(done =>
        {
            var log = TicketsLog.For("Roadmap");
            if (done.Exception is { } ex)
            {
                log.Warning(ex.GetBaseException(), "Couldn't assign {Id}'s branch", node.Id);
                notice = $"Couldn't assign {node.Id}: {ex.GetBaseException().Message}";
            }
            else if (done.Result.Count > 0)
            {
                foreach (var (id, error) in done.Result) log.Warning("Roadmap assign of {Id} failed: {Error}", id, error);
                notice = $"{done.Result.Count} of {node.Id}'s branch couldn't be {(email is null ? "unassigned" : "assigned")}: {done.Result[0].Error}";
            }
            Load();
        }, CancellationToken.None, TaskContinuationOptions.None, ui);
    }

    private void Go(List<string> to)
    {
        path = to;
        Rebuild();
        if (!settings.RoadmapSelection.SequenceEqual(path, StringComparer.OrdinalIgnoreCase))
        {
            settings.RoadmapSelection = [.. path];
            settings.Save();
        }
        Drilled?.Invoke();
    }

    /// <summary>Rebuilds the repo column, the columns right of it and the breadcrumb from the tree and the selection; a selected
    /// id no longer in the tree ends the selection there.</summary>
    private void Rebuild()
    {
        if (ReferenceEquals(tree, RoadmapTree.Empty)) return;
        var order = sort switch { LeastDoneSort => RoadmapSort.LeastDone, MostOpenSort => RoadmapSort.MostOpen, _ => RoadmapSort.Portfolio };
        var repoRows = tree.Shown(filter, order).Select(r => new RoadmapRowViewModel(r)).ToList();
        var repo = path.Count > 0 ? tree.Repos.FirstOrDefault(r => string.Equals(r.Repo, path[0], StringComparison.OrdinalIgnoreCase)) : null;
        var kept = new List<string>();
        var opened = new List<RoadmapColumnViewModel>();
        var trail = new List<RoadmapCrumb> { new("All repos", -1, true) };
        if (repo is not null)
        {
            kept.Add(repo.Repo);
            trail.Add(new(repo.Repo, 0, false));
            foreach (var r in repoRows) r.IsSelected = string.Equals(r.Id, repo.Repo, StringComparison.OrdinalIgnoreCase);
            var lines = settings.RoadmapDescriptionLines;
            IReadOnlyList<RoadmapNode> children = repo.Epics;
            var parent = repo.Repo;
            for (var depth = 1; children.Count > 0; depth++)
            {
                var rows = children.Select(n => new RoadmapRowViewModel(depth, n, lines)).ToList();
                opened.Add(new($"{TitleOf(children)} of {parent}", depth, rows));
                var picked = path.Count > depth ? rows.FirstOrDefault(b => string.Equals(b.Id, path[depth], StringComparison.OrdinalIgnoreCase)) : null;
                if (picked?.Node is not { } node) break;
                picked.IsSelected = true;
                kept.Add(node.Id);
                trail.Add(new(node.Name, depth, false));
                children = node.Children;
                parent = node.Name == node.Id ? node.Id : $"{node.Id} · {node.Name}";
            }
        }
        path = kept;
        Repos = repoRows;
        Columns = opened;
        trail[^1] = trail[^1] with { IsLast = true };
        Crumbs = trail;
        Raise(nameof(SelectedPath));
        Raise(nameof(ColumnWidth));
    }

    /// <summary>A column's title from its tickets' levels: "Epics", or "Features and tasks" for a mix.</summary>
    private static string TitleOf(IReadOnlyList<RoadmapNode> nodes)
    {
        var names = nodes.Select(n => n.Level).Distinct(StringComparer.OrdinalIgnoreCase).Select(l => l + "s").ToList();
        var text = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}
