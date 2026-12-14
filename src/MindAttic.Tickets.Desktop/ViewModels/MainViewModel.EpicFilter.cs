using System.Windows.Input;
using MindAttic.Components.Wpf.Mvvm;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Desktop.Data;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>
/// The epic filter (M.TIX-T188): clicking an epic (its Filter button in the Stories tree, or the palette while its details
/// show) narrows the Queue and Board to that epic and every ticket part of it, at any depth, until it's cleared. Other
/// views (Repos, Graph) aren't narrowed by it: they keep their own filters.
/// </summary>
public sealed partial class MainViewModel
{
    private string? epicFilterId;
    private string epicFilterTitle = "";

    /// <summary>The epic itself and every ticket under it by <c>part-of</c> links, without case; null with no epic picked.
    /// Rebuilt from each new snapshot, since a link added or removed changes what's under it.</summary>
    private HashSet<string>? epicScope;
    private Snapshot? epicScopeFrom;

    /// <summary>Narrows the Queue and Board to an epic: a <see cref="TreeNodeViewModel"/> at the epic level, or an epic's ID.</summary>
    public ICommand FilterToEpicCommand { get; private set; } = null!;

    public ICommand ClearEpicFilterCommand { get; private set; } = null!;

    /// <summary>The epic the Queue and Board are narrowed to, or null.</summary>
    public string? EpicFilterId => epicFilterId;

    public bool HasEpicFilter => epicFilterId is not null;

    /// <summary>Whether the "showing one epic" bar shows: an epic is picked and the Queue or Board is on screen.</summary>
    public bool ShowsEpicFilter => HasEpicFilter && (IsQueueView || IsBoardView);

    public string EpicFilterText => epicFilterId is null ? "" : $"Showing epic {epicFilterId} · {epicFilterTitle} and the tickets part of it";

    public string ClearEpicFilterName => epicFilterId is null ? "Clear the epic filter" : $"Stop showing only epic {epicFilterId}";

    private void InitEpicFilter()
    {
        FilterToEpicCommand = new RelayCommand(p => FilterToEpic(EpicIdOf(p)), p => EpicIdOf(p) is not null);
        ClearEpicFilterCommand = new RelayCommand(() => { ClearEpicFilter(); ApplyFilters(); StatusMessage = Announcement = "Epic filter cleared."; }, () => HasEpicFilter);
    }

    private static string? EpicIdOf(object? p) => p switch
    {
        TreeNodeViewModel { IsEpic: true } node => node.Id,
        string id when id.Length > 0 => id,
        _ => null,
    };

    /// <summary>Narrows the Queue and Board to <paramref name="id"/> and what's part of it, switching to the Queue unless the
    /// Board already shows.</summary>
    private void FilterToEpic(string? id)
    {
        if (id is null || snapshot is not { } s) return;
        var epic = s.Tickets.FirstOrDefault(t => t.Ticket.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        epicFilterId = epic?.Ticket.Id ?? id;
        epicFilterTitle = epic?.Ticket.Summary ?? "";
        epicScope = null;
        epicScopeFrom = null;
        RaiseEpicFilter();
        if (!IsQueueView && !IsBoardView) SelectedView = QueueView; // re-filters as it switches
        else ApplyFilters();
        StatusMessage = Announcement = $"Showing only epic {epicFilterId} and its tickets: {StatusMessage}";
    }

    /// <summary>Drops the epic filter without re-filtering (the caller does).</summary>
    private void ClearEpicFilter()
    {
        if (epicFilterId is null) return;
        epicFilterId = null;
        epicFilterTitle = "";
        epicScope = null;
        epicScopeFrom = null;
        RaiseEpicFilter();
    }

    private void RaiseEpicFilter()
    {
        Raise(nameof(EpicFilterId));
        Raise(nameof(HasEpicFilter));
        Raise(nameof(ShowsEpicFilter));
        Raise(nameof(EpicFilterText));
        Raise(nameof(ClearEpicFilterName));
        Raise(nameof(IsFiltered));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Whether <paramref name="t"/> is the picked epic or part of it (always true with no epic picked).</summary>
    private bool EpicMatch(Snapshot s, TicketInfo t)
    {
        if (epicFilterId is null) return true;
        if (!ReferenceEquals(epicScopeFrom, s) || epicScope is null)
        {
            epicScope = EpicScope(s, epicFilterId);
            epicScopeFrom = s;
            if (s.Tickets.FirstOrDefault(x => x.Ticket.Id.Equals(epicFilterId, StringComparison.OrdinalIgnoreCase)) is { } epic)
                epicFilterTitle = epic.Ticket.Summary;
        }
        return epicScope.Contains(t.Ticket.Id);
    }

    /// <summary>The epic and everything under it by <c>part-of</c> links (child part-of parent), at any depth: walked
    /// straight off the snapshot's links rather than building the whole workspace's graph on every keystroke.</summary>
    private static HashSet<string> EpicScope(Snapshot s, string epicId)
    {
        var children = s.Links.Where(l => l.Kind == TicketsDb.PartOf)
            .ToLookup(l => l.To, l => l.From, StringComparer.OrdinalIgnoreCase);
        var scope = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { epicId };
        var pending = new Stack<string>([epicId]);
        while (pending.Count > 0)
            foreach (var child in children[pending.Pop()])
                if (scope.Add(child)) pending.Push(child);
        return scope;
    }
}
