namespace MindAttic.Tickets.Desktop.Ui;

public interface IClipboard
{
    /// <summary>Puts <paramref name="text"/> on the clipboard; false when it couldn't, as when another app holds it open.</summary>
    bool SetText(string text);
}
