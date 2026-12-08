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
    /// <summary>Every node built so far, by its path from its root (<see cref="TreeNodeViewModel.Key"/>) without case: kept
    /// across refreshes so <see cref="TreeNodeViewModel.IsExpanded"/> survives a reload (the same reason <c>epicGroups</c>
    /// keeps its <c>EpicGroupViewModel</c>s). By path, not ID: a ticket part of two parents shows under each, as its own row.</summary>
    private readonly Dictionary<string, TreeNodeViewModel> treeNodes = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<TreeNodeViewModel> TreeRoots { get; } = [];

    /// <summary>The tree flattened depth-first, a collapsed node's descendants left out, with each row's
    /// <see cref="TreeNodeViewModel.Depth"/> set for its indent: what the list actually shows.</summary>
    public ObservableCollection<TreeNodeViewModel> TreeRows { get; } = [];

    public ICommand ToggleTreeNodeCommand { get; private set; } = null!;

    /// <summary>Opens a node where it always opens: a milestone on the Milestones tab, a ticket in Repos with its details.</summary>
    public ICommand OpenTreeNodeCommand { get; private set; } = null!;

    private void InitTree()
    {
        ToggleTreeNodeCommand = new RelayCommand(p => ToggleTreeNode(p as TreeNodeViewModel), p => p is TreeNodeViewModel { HasChildren: true });
        OpenTreeNodeCommand = new RelayCommand(p => OpenTreeNode(p as TreeNodeViewModel), p => p is TreeNodeViewModel { IsOpenable: true });
    }

    private void OpenTreeNode(TreeNodeViewModel? node)
    {
        if (node is not { IsOpenable: true }) return;
        if (node.Level != TreeNodeViewModel.MilestoneLevel) { GoTo(node.Id); return; }
        SelectedView = MilestonesView;
        if (MilestoneRows.FirstOrDefault(r => r.Id.Equals(node.Id, StringComparison.OrdinalIgnoreCase)) is { } row) SelectedMilestoneRow = row;
    }

    private void ToggleTreeNode(TreeNodeViewModel? node)
    {
        if (node is not { HasChildren: true }) return;
        node.IsExpanded = !node.IsExpanded;
        FlattenTree();
    }

    /// <summary>The snapshot the tree was last built from: a filter change re-runs <c>ApplyFilters</c> on the same one, and
    /// the tree (which no filter narrows) needn't be rebuilt for it.</summary>
    private Snapshot? treeBuiltFrom;

    /// <summary>Builds the tree from <paramref name="s"/> when the Stories view shows it and it isn't built from that
    /// snapshot already: the whole workspace's part-of graph is too big to rebuild on every keystroke in another view.</summary>
    private void ApplyTree(Snapshot s)
    {
        if (!IsStoriesView || ReferenceEquals(treeBuiltFrom, s)) return;
        treeBuiltFrom = s;
        var graph = TicketGraph.Build(s.Tickets.Select(t => (t.Repo, t.Ticket)), s.Links);
        var byId = new Dictionary<string, TicketInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in s.Tickets) byId.TryAdd(t.Ticket.Id, t);
        var rollups = new Dictionary<string, (int Done, int Total)>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        TreeNodeViewModel NodeFor(string key, string id, string level, string title, string status)
        {
            seen.Add(key);
            if (!treeNodes.TryGetValue(key, out var node))
            {
                node = new TreeNodeViewModel(key, id, level, title, status) { IsExpanded = level == TreeNodeViewModel.MilestoneLevel };
                treeNodes[key] = node;
            }
            else node.Retitle(level, title, status);
            return node;
        }

        // Depth-first, guarding against a part-of cycle (never happens in a healthy database, but a bad one shouldn't hang).
        TreeNodeViewModel Build(string key, string id, string level, string title, string status, HashSet<string> ancestors)
        {
            var node = NodeFor(key, id, level, title, status);
            var children = new List<TreeNodeViewModel>();
            foreach (var child in graph.Children(id).OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (!ancestors.Add(child.Id)) continue;
                var info = byId.GetValueOrDefault(child.Id);
                var childLevel = info is null ? "" : TicketsDb.LevelOf(info.Labels) ?? "";
                children.Add(Build(key + "/" + child.Id, child.Id, childLevel, info?.Ticket.Summary ?? child.Caption, info?.Ticket.Status ?? child.Status ?? "", ancestors));
                ancestors.Remove(child.Id);
            }
            node.Children.SyncBy(children, c => c.Key, c => c.Key, c => c, (_, _) => { });
            node.RaiseChildrenChanged();
            if (!rollups.TryGetValue(id, out var counts)) rollups[id] = counts = Rollup(id, graph);
            node.UpdateCounts(counts.Done, counts.Total);
            return node;
        }

        var roots = s.Milestones.OrderBy(m => m.Milestone.Order)
            .Select(m => Build(m.Milestone.Id, m.Milestone.Id, TreeNodeViewModel.MilestoneLevel, m.Milestone.Name, m.Milestone.State, [m.Milestone.Id]))
            .ToList();

        // Epics that are part of nothing (no milestone, no parent ticket) would otherwise never show: they go under one
        // last root of their own, its done/total summed over each epic and everything below it.
        var loose = s.Tickets
            .Where(t => TicketsDb.LevelOf(t.Labels) == TicketsDb.LevelEpic && graph.Parents(t.Ticket.Id).Count == 0)
            .OrderBy(t => t.Ticket.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (loose.Count > 0)
        {
            var bucket = NodeFor(TreeNodeViewModel.NoMilestoneId, TreeNodeViewModel.NoMilestoneId, TreeNodeViewModel.MilestoneLevel, "Epics on no milestone", "");
            var epics = loose.Select(t => Build(TreeNodeViewModel.NoMilestoneId + "/" + t.Ticket.Id, t.Ticket.Id, TicketsDb.LevelEpic, t.Ticket.Summary, t.Ticket.Status, [t.Ticket.Id])).ToList();
            bucket.Children.SyncBy(epics, c => c.Key, c => c.Key, c => c, (_, _) => { });
            bucket.RaiseChildrenChanged();
            var done = 0;
            var total = 0;
            foreach (var t in loose)
            {
                var (d, n) = Rollup(t.Ticket.Id, graph);
                var counts = t.Ticket.Status != TicketRules.WontDo;
                done += d + (counts && t.Ticket.Status == TicketRules.Closed ? 1 : 0);
                total += n + (counts ? 1 : 0);
            }
            bucket.UpdateCounts(done, total);
            roots.Add(bucket);
        }
        TreeRoots.SyncBy(roots, r => r.Key, r => r.Key, r => r, (_, _) => { });
        // A node no longer anywhere in the tree (its link removed, its milestone dropped) isn't kept around.
        foreach (var gone in treeNodes.Keys.Where(k => !seen.Contains(k)).ToList()) treeNodes.Remove(gone);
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
        TreeRows.SyncBy(flat, n => n.Key, n => n.Key, n => n, (_, _) => { });
    }
}
