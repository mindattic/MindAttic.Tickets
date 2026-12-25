using System.Collections.Specialized;
using System.ComponentModel;
using MindAttic.Components.Electron.Host;
using MindAttic.Tickets.Desktop.ViewModels;

namespace MindAttic.Tickets.UiHost;

/// <summary>The <c>queue</c> path: the header's summary, and how many tickets the Queue lists under the filters.</summary>
public sealed record QueueState(string Summary, int Shown);

/// <summary>The <c>view</c> path: the view on screen, and every view there is.</summary>
public sealed record ViewState(string Selected, IReadOnlyList<string> Choices);

/// <summary>The <c>filters</c> path: what's typed and picked in the filter bar, and the epic the Queue and Board are narrowed to.</summary>
public sealed record FiltersState(
    string Search, string Query, string QueryError, string SavedFilter, string Repo, string Status, string Type, string Approval,
    string Work, string Label, string? Epic, string EpicText, bool ShowArchived, bool GroupByRepo, string SortBy, bool SortDescending,
    bool IsFiltered, FilterChoices Choices);

/// <summary>What each filter can be set to.</summary>
public sealed record FilterChoices(
    IReadOnlyList<string> SavedFilters, IReadOnlyList<string> Repos, IReadOnlyList<string> Statuses, IReadOnlyList<string> Types,
    IReadOnlyList<string> Approvals, IReadOnlyList<string> Work, IReadOnlyList<string> Labels, IReadOnlyList<string> Sorts);

/// <summary>The <c>ticket</c> path: the ticket the detail pane shows, at the version it shows; null with none.</summary>
public sealed record TicketState(
    string Id, string Repo, string Name, string Summary, string Description, string Type, string Status, string Approval, long Priority,
    string Date, string Ref, IReadOnlyList<string> Labels, IReadOnlyList<string> Blockers, bool IsOpen, string WorkText,
    int Version, int VersionCount, string VersionText, string Error);

/// <summary>The <c>status</c> path: the status bar, and what a screen reader should say. <paramref name="AnnouncementNumber"/> goes
/// up with each announcement, so the same words said twice are still two.</summary>
public sealed record StatusState(string Message, string Announcement, int AnnouncementNumber, bool Busy, string LastRefresh, string Database);

/// <summary>The <c>zoom</c> path: 1 is 100%; the text is empty there.</summary>
public sealed record ZoomState(double Value, string Text, double Min, double Max, double Step);

/// <summary>
/// The model as the host's state, a path each for the queue summary, view, filters, selected ticket, status and zoom. Any change
/// in the model publishes them all once the work that made it is done; the state store compares each with what it holds and sends
/// clients a patch of the difference, or nothing. Used on the <see cref="ModelThread"/>.
/// </summary>
public sealed class ModelState(MainViewModel model, IElectronState state, ModelThread thread)
{
    public const string Queue = "queue", View = "view", Filters = "filters", Ticket = "ticket", Status = "status", Zoom = "zoom";

    private DetailViewModel? detail;
    private int announcements;
    private bool pending;

    /// <summary>Publishes the model as it is, so every path exists, then follows it.</summary>
    public void Start()
    {
        Publish();
        model.PropertyChanged += OnModelChanged;
        foreach (var list in new INotifyCollectionChanged[] { model.QueueRows, model.RepoChoices, model.LabelChoices, model.SavedFilterChoices })
            list.CollectionChanged += (_, _) => Changed();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The model empties an announcement before setting it, so that one said again still changes.
        if (e.PropertyName == nameof(MainViewModel.Announcement) && model.Announcement.Length > 0) announcements++;
        Changed();
    }

    private void OnDetailChanged(object? sender, PropertyChangedEventArgs e) => Changed();

    private void Changed()
    {
        if (pending) return;
        pending = true;
        thread.Post(() =>
        {
            pending = false;
            Publish();
        });
    }

    private void Publish()
    {
        if (!ReferenceEquals(detail, model.Detail))
        {
            if (detail is not null) detail.PropertyChanged -= OnDetailChanged;
            detail = model.Detail;
            if (detail is not null) detail.PropertyChanged += OnDetailChanged;
        }

        state.Set(Queue, new QueueState(model.Headline, model.QueueRows.Count));
        state.Set(View, new ViewState(model.SelectedView, model.Views));
        state.Set(Filters, new FiltersState(model.Search, model.Query, model.QueryError, model.SelectedSavedFilter, model.RepoFilter,
            model.StatusFilter, model.TypeFilter, model.ApprovalFilter, model.WorkFilter, model.LabelFilter, model.EpicFilterId,
            model.EpicFilterText, model.ShowArchived, model.GroupByRepo, model.SortBy, model.SortDescending, model.IsFiltered,
            new FilterChoices(model.SavedFilterChoices, model.RepoChoices, model.StatusChoices, model.TypeChoices, model.ApprovalChoices,
                model.WorkChoices, model.LabelChoices, model.SortChoices)));
        state.Set(Ticket, detail is null ? null : new TicketState(detail.Id, detail.Repo, detail.Name, detail.Summary, detail.Description,
            detail.Type, detail.Status, detail.Approval, detail.Priority, detail.Date, detail.Ref, detail.TicketLabels, detail.Blockers,
            detail.IsOpen, detail.WorkText, detail.VersionNumber, detail.VersionCount, detail.VersionText, detail.Error));
        state.Set(Status, new StatusState(model.StatusMessage, model.Announcement, announcements, model.Busy, model.LastRefresh, model.DbPath));
        state.Set(Zoom, new ZoomState(model.Zoom, model.ZoomText, MainViewModel.MinZoom, MainViewModel.MaxZoom, MainViewModel.ZoomStep));
    }
}
