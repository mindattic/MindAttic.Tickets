using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Desktop.ViewModels;

namespace MindAttic.Tickets.Desktop;

/// <summary>
/// The Roadmap (M.TIX-T541, moved here from the Orchestrator's page): drill-down columns, the repos then one list per opened
/// row, side by side. One window, opened from the main window's command palette or Ctrl+Shift+M, or by another app at a repo
/// or ticket; it reads the tree again whenever it's brought forward, and while open whenever tickets change.
/// </summary>
public partial class RoadmapWindow : Window
{
    private readonly RoadmapViewModel model;
    private readonly Func<string, Task> openTicket;

    public RoadmapWindow(RoadmapViewModel model, Func<string, Task> openTicket)
    {
        InitializeComponent();
        this.model = model;
        this.openTicket = openTicket;
        DataContext = model;
        model.Drilled += ScrollToNewest;
        Activated += (_, _) => model.Load();
        // Tickets change all the time (M.TIX-T615): follow the database as the main window does, reading the tree again once
        // the changes settle; a minimized window waits for Activated instead.
        var watch = new DatabaseWatch(model.DbPath, model.RefreshDebounce, model.RefreshPoll, () => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (IsVisible && WindowState != WindowState.Minimized) model.Load();
        }));
        Closed += (_, _) =>
        {
            watch.Dispose();
            model.Drilled -= ScrollToNewest;
        };
    }

    /// <summary>After a click opens a column, brings the newest column into view once it's laid out; with none open, scrolls
    /// back to the repos.</summary>
    private void ScrollToNewest() => Dispatcher.BeginInvoke(() =>
    {
        if (OpenColumns.Items.Count == 0) { Body.ScrollToLeftEnd(); return; }
        if (OpenColumns.ItemContainerGenerator.ContainerFromIndex(OpenColumns.Items.Count - 1) is FrameworkElement column)
            column.BringIntoView();
    }, DispatcherPriority.Loaded);

    private void Close_Executed(object sender, ExecutedRoutedEventArgs e) => Close();

    /// <summary>A ticket row's right-click: assign it and every open ticket under it to a member, or unassign them (M.TIX-T614),
    /// open it in the main window, or copy its id.</summary>
    private void Row_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button { DataContext: RoadmapRowViewModel { Node: { } node } row } button) return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = button, Placement = e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint };
        menu.SetResourceReference(StyleProperty, "MaDropdownMenu");
        AutomationProperties.SetName(menu, $"{node.Id} actions");
        var tasks = node.OpenTasks == 1 ? "1 task" : $"{node.OpenTasks} tasks";
        var hasOpen = node.OpenBranch().Count > 0;
        var assign = Item($"Assign to… ({tasks})");
        assign.IsEnabled = hasOpen;
        assign.Click += (_, _) =>
        {
            var answer = new Dialogs(this).Ask(new Prompt($"Assign {node.Id} and everything open under it",
                "Each is approved and then dispatched only on this member's login; a feature or epic waits for its tests once its tasks are done.",
                "Member's login email", Initial: node.Assignee ?? "", Ok: "Assign"));
            if (answer is not null && answer.Text.Trim() is { Length: > 0 } email) model.AssignBranch(row, email);
        };
        menu.Items.Add(assign);
        var unassign = Item($"Unassign ({tasks})");
        unassign.IsEnabled = hasOpen;
        unassign.Click += (_, _) => model.AssignBranch(row, null);
        menu.Items.Add(unassign);
        var open = Item($"Open {node.Id}");
        open.Click += async (_, _) => await openTicket(node.Id);
        menu.Items.Add(open);
        var copy = Item("Copy id");
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(node.Id); }
            catch (System.Runtime.InteropServices.ExternalException) { }
        };
        menu.Items.Add(copy);
        menu.IsOpen = true;
    }

    private static MenuItem Item(string header)
    {
        var item = new MenuItem { Header = header };
        item.SetResourceReference(StyleProperty, "MaDropdownMenuItem");
        AutomationProperties.SetName(item, header);
        return item;
    }
}
