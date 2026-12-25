using System.Runtime.InteropServices;
using System.Windows;
using MindAttic.Tickets.Desktop.Ui;

namespace MindAttic.Tickets.Desktop;

/// <summary>The Windows clipboard.</summary>
public sealed class WpfClipboard : IClipboard
{
    public bool SetText(string text)
    {
        try { Clipboard.SetText(text); return true; }
        catch (ExternalException) { return false; }
    }
}
