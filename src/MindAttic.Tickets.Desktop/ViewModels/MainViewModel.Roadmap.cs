using System.Windows.Input;
using MindAttic.Components.Wpf.Mvvm;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>The Roadmap (M.TIX-T541): its own window, which the app opens when this asks for it.</summary>
public sealed partial class MainViewModel
{
    private RoadmapViewModel? roadmap;
    private ICommand? showRoadmapCommand;

    /// <summary>The Roadmap's view model, one for the app.</summary>
    public RoadmapViewModel Roadmap => roadmap ??= new RoadmapViewModel(store.Root, settings);

    /// <summary>Asks the app to show the Roadmap window, at a repo or ticket when given (null, null: where it was left).</summary>
    public event Action<string?, string?>? RoadmapRequested;

    /// <summary>The command palette's Roadmap entry and Ctrl+Shift+M.</summary>
    public ICommand ShowRoadmapCommand => showRoadmapCommand ??= new RelayCommand(() => ShowRoadmap(null, null));

    /// <summary>Shows the Roadmap, opened at <paramref name="repo"/> or at the ticket <paramref name="id"/> when given.</summary>
    public void ShowRoadmap(string? repo, string? id) => RoadmapRequested?.Invoke(repo, id);
}
