using System.Windows;
using MindAttic.Components.Wpf.Controls;
using MindAttic.Tickets.Desktop.ViewModels;

namespace MindAttic.Tickets.Desktop;

/// <summary>The real dialogs, owned by the main window (so they open centred on it and return focus to it).</summary>
public sealed class Dialogs(Window owner) : IDialogs
{
    public PromptAnswer? Ask(Prompt prompt)
    {
        // A prompt with no text field and no choice is a plain confirm/alert: MaMessageBox.Show
        // (3.3.1) stands in for the ad-hoc PromptWindow, which otherwise only has those to offer.
        if (prompt.TextLabel is null && prompt.Choices is not { Count: > 0 })
        {
            var result = MaMessageBox.Show(owner, prompt.Message, prompt.Title, MessageBoxButton.OKCancel);
            return result == MessageBoxResult.OK ? new PromptAnswer(null, "") : null;
        }
        // A choice or a text field (M.TIX-T178): the main window owns PromptModal, an MaModal hosted in its own root
        // Grid, and AskPrompt pumps a nested dispatcher frame to keep this call synchronous, as every caller expects.
        return ((MainWindow)owner).AskPrompt(prompt);
    }

    public NewTicket? NewTicket(IReadOnlyList<string> repos, string? repo, string type) =>
        NewTicket(new NewTicketRequest(repos, repo, type, (_, _) => []));

    public NewTicket? NewTicket(NewTicketRequest request)
    {
        var w = new NewTicketWindow(request) { Owner = owner };
        return w.ShowDialog() == true ? w.Result : null;
    }

    public string? SaveFile(string title, string fileName, string filter)
    {
        var d = new Microsoft.Win32.SaveFileDialog { Title = title, FileName = fileName, Filter = filter, AddExtension = true, OverwritePrompt = true };
        return d.ShowDialog(owner) == true ? d.FileName : null;
    }
}
