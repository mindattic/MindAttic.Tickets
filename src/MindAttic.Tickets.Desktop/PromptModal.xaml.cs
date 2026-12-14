using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using MindAttic.Components.Wpf.Controls;
using MindAttic.Tickets.Desktop.ViewModels;

namespace MindAttic.Tickets.Desktop;

/// <summary>
/// A small question: an optional choice and an optional line of text, with the error said beside it (3.3.1). An
/// <see cref="MaModal"/> over the main window's own content rather than a window of its own (M.TIX-T178): the main
/// window adds one to its root Grid and <see cref="Ask"/> keeps the call synchronous, as every caller expects.
/// </summary>
public partial class PromptModal : MaModal
{
    private Prompt? prompt;
    private PromptAnswer? result;
    private DispatcherFrame? frame;

    public PromptModal()
    {
        InitializeComponent();
        Opened += (_, _) => FocusStart();
        Closed += (_, _) => { if (frame is not null) frame.Continue = false; };
    }

    /// <summary>Shows <paramref name="question"/> and waits, in a nested dispatcher frame (the way
    /// <see cref="Window.ShowDialog"/> does), until it's answered or dismissed. Null when it was cancelled: the
    /// Cancel button, Esc, the close button or a click on the backdrop.</summary>
    public PromptAnswer? Ask(Prompt question)
    {
        if (IsOpen) throw new InvalidOperationException("A prompt is already open.");
        Fill(question);
        result = null;
        frame = new DispatcherFrame();
        SetCurrentValue(IsOpenProperty, true);
        try { Dispatcher.PushFrame(frame); }
        finally { frame = null; }
        return result;
    }

    private void Fill(Prompt p)
    {
        prompt = p;
        Title = p.Title;
        Message.Text = p.Message;
        Message.Visibility = string.IsNullOrEmpty(p.Message) ? Visibility.Collapsed : Visibility.Visible;
        OkButton.Content = p.Ok;
        Error.Visibility = Visibility.Collapsed;

        ChoicePanel.Visibility = p.Choices is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ChoiceLabel.Content = p.ChoiceLabel ?? "Choice";
        AutomationProperties.SetName(Choice, p.ChoiceLabel ?? "Choice");
        Choice.ItemsSource = p.Choices;
        Choice.SelectedItem = p.Choice ?? p.Choices?.FirstOrDefault();

        TextPanel.Visibility = p.TextLabel is null ? Visibility.Collapsed : Visibility.Visible;
        TextLabel.Content = p.TextLabel;
        AutomationProperties.SetName(Answer, p.TextLabel ?? "");
        AutomationProperties.SetIsRequiredForForm(Answer, p.TextRequired);
        Answer.Text = p.Initial ?? "";
        Answer.AcceptsReturn = p.Multiline;
        Answer.MinHeight = p.Multiline ? 180 : 34;
        Answer.MaxHeight = p.Multiline ? 420 : double.PositiveInfinity;
        Answer.VerticalContentAlignment = p.Multiline ? VerticalAlignment.Top : VerticalAlignment.Center;
        Answer.VerticalScrollBarVisibility = p.Multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    // MaModal focuses the card's first tab stop; the answer itself is where typing should start.
    private void FocusStart()
    {
        if (prompt is null) return;
        UIElement target = prompt.TextLabel is not null ? Answer : prompt.Choices is { Count: > 0 } ? Choice : OkButton;
        target.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (prompt is null) return;
        if (prompt.TextLabel is not null && prompt.TextRequired && string.IsNullOrWhiteSpace(Answer.Text))
        {
            Error.Text = $"{prompt.TextLabel} is required.";
            Error.Visibility = Visibility.Visible;
            (UIElementAutomationPeer.FromElement(Error) ?? UIElementAutomationPeer.CreatePeerForElement(Error))?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            Answer.Focus();
            return;
        }
        // A multi-line answer keeps its indentation (markdown); the store trims what doesn't matter.
        result = new PromptAnswer(Choice.SelectedItem as string, prompt.Multiline ? Answer.Text : Answer.Text.Trim());
        SetCurrentValue(IsOpenProperty, false);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => RequestClose();
}
