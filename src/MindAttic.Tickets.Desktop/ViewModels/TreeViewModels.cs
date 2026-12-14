using System.Collections.ObjectModel;
using MindAttic.Components.Wpf.Mvvm;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>
/// One node of the Tree view (M.TIX-T405): a milestone, or a ticket at whatever level its <c>level:</c> label names (epic,
/// feature, story or task; blank for a ticket with none). Built from <c>part-of</c> links, nested under the ticket or
/// milestone it's part of. Kept and updated in place across refreshes (keyed by <see cref="Key"/>, like
/// <c>EpicGroupViewModel</c>), so <see cref="IsExpanded"/> survives a reload.
/// </summary>
public sealed class TreeNodeViewModel : ObservableObject
{
    /// <summary>The root level, for a milestone node: milestones aren't tickets, so they carry no <c>level:</c> label.</summary>
    public const string MilestoneLevel = "milestone";

    /// <summary>The ID of the last root, holding the epics that are part of nothing: not a milestone, so nothing to open.</summary>
    public const string NoMilestoneId = "(no milestone)";

    private string title;
    private string status;
    private bool isExpanded;
    private int depth;
    private int doneCount, totalCount;

    public TreeNodeViewModel(string key, string id, string level, string title, string status)
    {
        Key = key;
        Id = id;
        Level = level;
        this.title = title;
        this.status = status;
    }

    /// <summary>Its path from its root, IDs joined by '/': unique per row, where <see cref="Id"/> isn't (a ticket part of
    /// two parents shows under each).</summary>
    public string Key { get; }

    public string Id { get; }

    /// <summary>"milestone", "epic", "feature", "story", "task", or "" for a ticket with no <c>level:</c> label.</summary>
    public string Level { get; private set; }

    public string LevelText => Level.Length == 0 ? "ticket" : Level;
    public string Title { get => title; private set => Set(ref title, value); }
    public string Status { get => status; private set { if (Set(ref status, value)) Raise(nameof(StatusText)); } }

    public string StatusText => Status switch
    {
        "closed" => "✅ closed",
        "wont-do" => "🚫 won't do",
        "open" => "⬜ open",
        _ => Status,
    };

    public string Heading => $"{Id} · {Title}";

    /// <summary>A milestone or a ticket opens elsewhere (<c>OpenTreeNodeCommand</c>); the no-milestone root doesn't.</summary>
    public bool IsOpenable => Id != NoMilestoneId;

    public string OpenName => $"Open {Heading}";

    /// <summary>An epic's node offers a Filter button that narrows the Queue and Board to it (M.TIX-T188).</summary>
    public bool IsEpic => Level == MindAttic.Tickets.Data.TicketsDb.LevelEpic;

    public string FilterName => $"Show only epic {Id} and its tickets in the Queue and Board";

    public ObservableCollection<TreeNodeViewModel> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;

    /// <summary>How deep it sits under the roots (0 for a milestone), set each time the tree is flattened for display.</summary>
    public int Depth { get => depth; private set => Set(ref depth, value); }

    /// <summary>A spacer's width standing in for its indent (20px a level), so a flat list reads as a tree.</summary>
    public double IndentWidth => Depth * 20.0;

    /// <summary>Whether its children show below it. Toggled by <c>ToggleTreeNodeCommand</c>.</summary>
    public bool IsExpanded { get => isExpanded; set { if (Set(ref isExpanded, value)) Raise(nameof(ChevronGlyph)); } }

    /// <summary>Segoe Fluent Icons/MDL2 Assets chevron: down while expanded, right while collapsed, blank with no children.</summary>
    public string ChevronGlyph => !HasChildren ? "" : IsExpanded ? "" : "";
    public string ToggleName => $"{(IsExpanded ? "Collapse" : "Expand")} {Heading}";

    /// <summary>Every ticket below it in the part-of tree, at any depth, that isn't won't-do (how <c>TicketsDb.MilestoneProgress</c>
    /// counts a milestone's own progress): how many of those are done, and how many there are.</summary>
    public int DoneCount { get => doneCount; private set => Set(ref doneCount, value); }
    public int TotalCount { get => totalCount; private set => Set(ref totalCount, value); }

    public double DoneFraction => TotalCount == 0 ? 0 : (double)DoneCount / TotalCount;
    public string RollupText => TotalCount == 0 ? "No tickets under it yet" : $"{DoneCount}/{TotalCount} done";

    public string SpokenName => $"{Heading}, {LevelText}, {StatusText}, {RollupText}";

    internal void Retitle(string level, string newTitle, string newStatus)
    {
        Level = level;
        Raise(nameof(Level));
        Raise(nameof(LevelText));
        Raise(nameof(IsEpic));
        Title = newTitle;
        Status = newStatus;
    }

    internal void SetDepth(int d)
    {
        Depth = d;
        Raise(nameof(IndentWidth));
    }

    /// <summary>Call after <see cref="Children"/> is synced: its count may have changed what the chevron shows.</summary>
    internal void RaiseChildrenChanged()
    {
        Raise(nameof(HasChildren));
        Raise(nameof(ChevronGlyph));
    }

    internal void UpdateCounts(int done, int total)
    {
        DoneCount = done;
        TotalCount = total;
        Raise(nameof(DoneFraction));
        Raise(nameof(RollupText));
        Raise(nameof(SpokenName));
    }

    public override string ToString() => Heading;
}
