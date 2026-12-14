namespace MindAttic.Tickets.Data;

/// <summary>One file of the readable dump (M.TIX-T1041): its name inside <see cref="TicketsDb.DumpFolderRelativePath"/> and its text.
/// The dump is no longer written or committed by <c>tickets db sync</c> (M.TIX-T1044); <see cref="TicketsDb.DumpParts"/> still
/// produces it on demand.</summary>
public sealed record DumpPart(string Name, string Text);
