using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace MindAttic.Tickets.Desktop.ViewModels;

/// <summary>Keyboard commands the window handles itself (they touch focus, not data).</summary>
public static class WindowCommands
{
    public static readonly RoutedCommand FocusSearch = new(nameof(FocusSearch), typeof(WindowCommands));
    public static readonly RoutedCommand Escape = new(nameof(Escape), typeof(WindowCommands));
    public static readonly RoutedCommand ShowQueue = new(nameof(ShowQueue), typeof(WindowCommands));
    public static readonly RoutedCommand ShowTickets = new(nameof(ShowTickets), typeof(WindowCommands));
    public static readonly RoutedCommand ShowAudit = new(nameof(ShowAudit), typeof(WindowCommands));
    public static readonly RoutedCommand ShowBoard = new(nameof(ShowBoard), typeof(WindowCommands));
    public static readonly RoutedCommand ShowActivity = new(nameof(ShowActivity), typeof(WindowCommands));
    public static readonly RoutedCommand ShowStats = new(nameof(ShowStats), typeof(WindowCommands));
    public static readonly RoutedCommand ShowStories = new(nameof(ShowStories), typeof(WindowCommands));
    public static readonly RoutedCommand ShowGraph = new(nameof(ShowGraph), typeof(WindowCommands));
    public static readonly RoutedCommand ShowMilestones = new(nameof(ShowMilestones), typeof(WindowCommands));
    public static readonly RoutedCommand Help = new(nameof(Help), typeof(WindowCommands));

    /// <summary>Ctrl+S: saves the story being edited in the Stories view (M.TIX-T82).</summary>
    public static readonly RoutedCommand SaveStory = new(nameof(SaveStory), typeof(WindowCommands));

    /// <summary>Ctrl+Z: undoes the last ticket change (M.TIX-T80), except in a text box, which keeps its own undo.</summary>
    public static readonly RoutedCommand Undo = new(nameof(Undo), typeof(WindowCommands));
    public static readonly RoutedCommand CommandPalette = new(nameof(CommandPalette), typeof(WindowCommands));
}

public static class Converters
{
    public static readonly IValueConverter EmptyToCollapsed = new Converter(v => string.IsNullOrEmpty(v as string) ? Visibility.Collapsed : Visibility.Visible);
    public static readonly IValueConverter ZeroToVisible = new Converter(v => v is 0 ? Visibility.Visible : Visibility.Collapsed);
    public static readonly IValueConverter TrueToCollapsed = new Converter(v => v is true ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>Visible for an int greater than zero (an epic's blocked-ticket count badge); Collapsed for zero or less.</summary>
    public static readonly IValueConverter PositiveToVisible = new Converter(v => v is int n && n > 0 ? Visibility.Visible : Visibility.Collapsed);

    /// <summary>A theme brush by its resource key ("MaAccent"); null when the theme has none by that name.</summary>
    public static readonly IValueConverter ThemeBrush = new Converter(v => v is string key ? Application.Current?.TryFindResource(key) as Brush : null);

    private sealed class Converter(Func<object?, object?> convert) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
