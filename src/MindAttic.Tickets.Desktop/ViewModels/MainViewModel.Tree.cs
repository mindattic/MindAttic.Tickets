using System.Collections.ObjectModel;
using System.Windows.Input;
using MindAttic.Components.Wpf.Mvvm;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>
/// The Tree view (M.TIX-T405, shown on the Stories tab in its place): milestone &gt; epic &gt; feature &gt; story &gt; task,
/// built from <c>part-of</c> links (child part-of parent) and each ticket's <c>level:</c> label, each node showing a
/// done/total rollup over its part-of descendants. Read-only: a milestone or ticket opens where it always has (the
/// Milestones tab, or the detail pane) rather than in an editor here.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Every node built so far, by ID without case: kept across refreshes so <see cref="TreeNodeViewModel.IsExpanded"/>
    /// survives a reload (the same reason <c>epicGroups</c> keeps its <c>EpicGroupViewModel</c>s).</summary>
    private readonly Dictionary<string, TreeNodeViewModel> treeNodes = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<TreeNodeViewModel> TreeRoots { get; } = [];

    /// <summary>The tree flattened depth-first, a collapsed node's descendants left out, with each row's
    /// <see cref="TreeNodeViewModel.Depth"/> set for its indent: what the list actually shows.</summary>
    public ObservableCollection<TreeNodeViewModel> TreeRows { get; } = [];

    public ICommand ToggleTreeNodeCommand { get; private set; } = null!;

    private void InitTree() => ToggleTreeNodeCommand = new RelayCommand(p => ToggleTreeNode(p as TreeNodeViewModel), p => p is TreeNodeViewModel { HasChildren: true });

    private void ToggleTreeNode(TreeNodeViewModel? node)
    {
        if (node is not { HasChildren: true }) return;
        node.IsExpanded = !node.IsExpanded;
        FlattenTree();
    }

    private void ApplyTree(Snapshot s)
    {
        var graph = TicketGraph.Build(s.Tickets.Select(t => (t.Repo, t.Ticket)), s.Links);
        var byId = s.Tickets.ToDictionary(t => t.Ticket.Id, StringComparer.OrdinalIgnoreCase);

        TreeNodeViewModel NodeFor(string id, string level, string title, string status)
        {
            if (!treeNodes.TryGetValue(id, out var node))
            {
                node = new TreeNodeViewModel(id, level, title, status) { IsExpanded = level == TreeNodeViewModel.MilestoneLevel };
                treeNodes[id] = node;
            }
            else node.Retitle(level, title, status);
            return node;
        }

        // Depth-first, guarding against a part-of cycle (never happens in a healthy database, but a bad one shouldn't hang).
        TreeNodeViewModel Build(string id, string level, string title, string status, HashSet<string> ancestors)
        {
            var node = NodeFor(id, level, title, status);
            var children = new List<TreeNodeViewModel>();
            foreach (var child in graph.Children(id).OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (!ancestors.Add(child.Id)) continue;
                var info = byId.GetValueOrDefault(child.Id);
                var childLevel = info is null ? "" : TicketsDb.LevelOf(info.Labels) ?? "";
                children.Add(Build(child.Id, childLevel, info?.Ticket.Summary ?? child.Caption, info?.Ticket.Status ?? child.Status ?? "", ancestors));
                ancestors.Remove(child.Id);
            }
            node.Children.SyncBy(children, c => c.Id, c => c.Id, c => c, (_, _) => { });
            node.RaiseChildrenChanged();
            var (done, total) = Rollup(id, graph);
            node.UpdateCounts(done, total);
            return node;
        }

        var roots = s.Milestones.OrderBy(m => m.Milestone.Order)
            .Select(m => Build(m.Milestone.Id, TreeNodeViewModel.MilestoneLevel, m.Milestone.Name, m.Milestone.State, [m.Milestone.Id]))
            .ToList();
        TreeRoots.SyncBy(roots, r => r.Id, r => r.Id, r => r, (_, _) => { });
        FlattenTree();
    }

    /// <summary>Every ticket below <paramref name="id"/> in the part-of tree, at any depth, that isn't won't-do (the rule
    /// <c>TicketsDb.MilestoneProgress</c> uses for a milestone's own total): how many of those are closed, and how many there are.</summary>
    private static (int Done, int Total) Rollup(string id, TicketGraph graph)
    {
        var counted = graph.Descendants(id).Where(n => n.IsTicket && n.Status != TicketRules.WontDo).ToList();
        return (counted.Count(n => n.Status == TicketRules.Closed), counted.Count);
    }

    /// <summary>Rebuilds <see cref="TreeRows"/> from <see cref="TreeRoots"/>: a collapsed node's descendants are left out,
    /// and every shown node's <see cref="TreeNodeViewModel.Depth"/> is set for its indent.</summary>
    private void FlattenTree()
    {
        var flat = new List<TreeNodeViewModel>();
        void Walk(TreeNodeViewModel n, int depth)
        {
            n.SetDepth(depth);
            flat.Add(n);
            if (n.IsExpanded) foreach (var c in n.Children) Walk(c, depth + 1);
        }
        foreach (var r in TreeRoots) Walk(r, 0);
        TreeRows.SyncBy(flat, n => n.Id, n => n.Id, n => n, (_, _) => { });
    }
}
